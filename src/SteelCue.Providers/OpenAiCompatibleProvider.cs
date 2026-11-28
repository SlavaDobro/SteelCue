using System.ClientModel;
using System.ClientModel.Primitives;
using System.Runtime.CompilerServices;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Models;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Llm;

namespace SteelCue.Providers;

/// <summary>OpenAI и любые серверы с совместимым Chat Completions API.</summary>
public sealed class OpenAiCompatibleProvider : ILlmProvider
{
    private const string PlaceholderKey = "not-required";
    private static readonly Uri OfficialEndpoint = new("https://api.openai.com/v1");

    private static readonly string[] NonChatMarkers =
    [
        "embedding", "whisper", "tts", "dall-e", "moderation", "transcribe", "realtime", "image", "audio", "sora",
        "davinci", "babbage",
    ];

    private readonly bool _isOfficial;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _workingEffort = new();

    private OpenAiCompatibleProvider(string id, string displayName, bool isOfficial)
    {
        Id = id;
        DisplayName = displayName;
        _isOfficial = isOfficial;
        Traits = new LlmProviderTraits(RequiresApiKey: isOfficial, RequiresEndpoint: !isOfficial);
    }

    public string Id { get; }

    public string DisplayName { get; }

    public LlmProviderTraits Traits { get; }

    // Список моделей OpenAI меняется часто, поэтому модель выбирается из ответа API.
    public string? SuggestedModel => null;

    public static OpenAiCompatibleProvider CreateOpenAi() => new("openai", "OpenAI", isOfficial: true);

    public static OpenAiCompatibleProvider CreateCustom() => new("custom", "OpenAI-совместимый endpoint", isOfficial: false);

    public async Task<IReadOnlyList<LlmModelInfo>> ListModelsAsync(LlmConnection connection, CancellationToken cancellationToken)
    {
        var (credential, options) = BuildClientParts(connection);
        var client = new OpenAIModelClient(credential, options);

        try
        {
            var response = await client.GetModelsAsync(cancellationToken).ConfigureAwait(false);
            return response.Value
                .Select(m => m.Id)
                .Where(id => !_isOfficial || !NonChatMarkers.Any(marker => id.Contains(marker, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(id => id, StringComparer.OrdinalIgnoreCase)
                .Select(id => new LlmModelInfo(id, id))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not LlmException)
        {
            throw Map(ex);
        }
    }

    public Task WarmUpAsync(LlmConnection connection, CancellationToken cancellationToken)
    {
        var endpoint = _isOfficial ? OfficialEndpoint : connection.Endpoint;
        return endpoint is not null && ProviderSupport.IsSafeEndpoint(endpoint)
            ? ProviderSupport.WarmUpAsync(endpoint, cancellationToken)
            : Task.CompletedTask;
    }

    public async IAsyncEnumerable<LlmStreamItem> StreamAsync(
        LlmConnection connection,
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Модели поддерживают разные уровни: если сервер отклонил уровень, пробуем следующий
        // и запоминаем рабочий для этой модели, чтобы не тратить лишний запрос в следующий раз.
        var candidates = EffortCandidates(request.Reasoning);
        var key = $"{connection.Endpoint?.ToString() ?? "openai"}|{request.Model}|{request.Reasoning}";
        var start = _workingEffort.TryGetValue(key, out var known) ? Math.Max(0, Array.IndexOf(candidates, known)) : 0;

        for (var index = start; index < candidates.Length; index++)
        {
            var effort = candidates[index];
            var produced = false;
            var tryNext = false;
            var enumerator = StreamOnceAsync(connection, request, effort, cancellationToken).GetAsyncEnumerator(cancellationToken);
            await using (enumerator.ConfigureAwait(false))
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (LlmException ex) when (!produced && effort is not null
                                                  && ex.Kind == LlmErrorKind.BadRequest
                                                  && index < candidates.Length - 1)
                    {
                        tryNext = true;
                        break;
                    }

                    if (!hasNext)
                    {
                        break;
                    }

                    produced = true;
                    yield return enumerator.Current;
                }
            }

            if (!tryNext)
            {
                _workingEffort[key] = effort;
                yield break;
            }

            Diag.Info("OpenAI", $"Модель не приняла уровень рассуждения «{effort}», пробую следующий.");
        }
    }

    internal static string?[] EffortCandidates(ReasoningLevel level) => level switch
    {
        ReasoningLevel.Minimal => ["none", "minimal", "low", null],
        ReasoningLevel.Low => ["low", null],
        ReasoningLevel.Medium => ["medium", null],
        ReasoningLevel.High => ["high", null],
        _ => [null],
    };

    private async IAsyncEnumerable<LlmStreamItem> StreamOnceAsync(
        LlmConnection connection,
        LlmRequest request,
        string? effort,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (credential, options) = BuildClientParts(connection);
        var client = new ChatClient(request.Model, credential, options);

        var userText = string.IsNullOrEmpty(request.StableContext)
            ? request.UserPrompt
            : request.StableContext + "\n" + request.UserPrompt;

        var userParts = new List<ChatMessageContentPart>();
        foreach (var image in request.Images ?? [])
        {
            userParts.Add(ChatMessageContentPart.CreateImagePart(
                BinaryData.FromBytes(image.Data), image.MediaType, ChatImageDetailLevel.High));
        }

        userParts.Add(ChatMessageContentPart.CreateTextPart(userText));
        ChatMessage[] messages = [new SystemChatMessage(request.SystemPrompt), new UserChatMessage(userParts)];

        var chatOptions = new ChatCompletionOptions();
        if (_isOfficial)
        {
            chatOptions.MaxOutputTokenCount = request.MaxOutputTokens;
        }
        else
        {
            // Совместимые серверы чаще понимают классическое поле max_tokens.
#pragma warning disable SCME0001
            chatOptions.Patch.Set("$.max_tokens"u8, request.MaxOutputTokens);
#pragma warning restore SCME0001
        }

        if (effort is not null)
        {
#pragma warning disable SCME0001
            chatOptions.Patch.Set("$.reasoning_effort"u8, effort);
#pragma warning restore SCME0001
        }

        using var watchdog = new StreamWatchdog(request.IdleTimeout, cancellationToken);
        var finish = LlmFinishReason.Completed;

        IAsyncEnumerator<StreamingChatCompletionUpdate> enumerator;
        try
        {
            enumerator = client
                .CompleteChatStreamingAsync(messages, chatOptions, watchdog.Token)
                .GetAsyncEnumerator(watchdog.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw Map(ex);
        }

        await using (enumerator.ConfigureAwait(false))
        {
            while (true)
            {
                bool hasNext;
                try
                {
                    hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (watchdog.TimedOut)
                {
                    throw ProviderSupport.Timeout_(DisplayName);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (watchdog.TimedOut)
                    {
                        throw ProviderSupport.Timeout_(DisplayName);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    throw Map(ex);
                }

                if (!hasNext)
                {
                    break;
                }

                watchdog.Touch();
                var update = enumerator.Current;

                if (update.FinishReason is ChatFinishReason.Length)
                {
                    finish = LlmFinishReason.Truncated;
                }
                else if (update.FinishReason is ChatFinishReason.ContentFilter)
                {
                    throw new LlmException(LlmErrorKind.Refused, $"{DisplayName}: ответ заблокирован фильтром содержимого.");
                }

                foreach (var part in update.ContentUpdate)
                {
                    if (!string.IsNullOrEmpty(part.Text))
                    {
                        yield return LlmStreamItem.Delta(part.Text);
                    }
                }
            }
        }

        yield return LlmStreamItem.Done(finish);
    }

    private (ApiKeyCredential Credential, OpenAIClientOptions Options) BuildClientParts(LlmConnection connection)
    {
        if (Traits.RequiresApiKey && string.IsNullOrWhiteSpace(connection.ApiKey))
        {
            throw new LlmException(LlmErrorKind.NotConfigured, $"Добавьте API-ключ {DisplayName} в настройках.");
        }

        var options = new OpenAIClientOptions
        {
            RetryPolicy = new ClientRetryPolicy(maxRetries: 1),
            Transport = new HttpClientPipelineTransport(ProviderSupport.Http),
            // Тайм-аут потока контролирует StreamWatchdog.
            NetworkTimeout = Timeout.InfiniteTimeSpan,
        };

        if (!_isOfficial)
        {
            if (connection.Endpoint is null)
            {
                throw new LlmException(LlmErrorKind.NotConfigured, "Укажите адрес OpenAI-совместимого сервера.");
            }

            if (!ProviderSupport.IsSafeEndpoint(connection.Endpoint))
            {
                throw new LlmException(
                    LlmErrorKind.NotConfigured,
                    "Адрес должен использовать HTTPS. HTTP разрешён только для этого компьютера и локальной сети.");
            }

            options.Endpoint = connection.Endpoint;
        }
        else
        {
            // Адрес задан явно, чтобы переменные окружения не перенаправили ключ и текст разговора.
            options.Endpoint = OfficialEndpoint;
        }

        var key = string.IsNullOrWhiteSpace(connection.ApiKey) ? PlaceholderKey : connection.ApiKey;
        return (new ApiKeyCredential(key), options);
    }

    private LlmException Map(Exception exception)
    {
        if (exception is LlmException llm)
        {
            return llm;
        }

        if (exception is ClientResultException result && result.Status != 0)
        {
            TimeSpan? retryAfter = null;
            var raw = result.GetRawResponse();
            if (raw is not null && raw.Headers.TryGetValue("Retry-After", out var header))
            {
                retryAfter = ProviderSupport.ParseRetryAfter(header);
            }

            return ProviderSupport.FromStatus(result.Status, retryAfter, DisplayName);
        }

        return exception is ClientResultException || ProviderSupport.IsNetworkFailure(exception)
            ? ProviderSupport.Network(DisplayName)
            : new LlmException(LlmErrorKind.Unknown, $"{DisplayName}: не удалось обработать ответ сервера.");
    }
}
