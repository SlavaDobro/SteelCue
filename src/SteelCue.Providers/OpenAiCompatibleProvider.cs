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
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Effort, bool CompletionTokens)> _working = new();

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
        // Если сервер отклонил параметр, повторяем запрос с другим вариантом и запоминаем рабочий:
        // • поле длины ответа: новые модели GPT принимают только max_completion_tokens;
        // • уровень рассуждения: не каждая модель знает каждый уровень.
        var efforts = EffortCandidates(request.Reasoning);
        var key = $"{connection.Endpoint?.ToString() ?? "openai"}|{request.Model}|{request.Reasoning}";
        var (index, completionTokens) = _working.TryGetValue(key, out var known) ? known : (0, _isOfficial);

        while (true)
        {
            var effort = efforts[index];
            var produced = false;
            var retry = false;
            var enumerator = StreamOnceAsync(connection, request, effort, completionTokens, cancellationToken).GetAsyncEnumerator(cancellationToken);
            await using (enumerator.ConfigureAwait(false))
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (LlmException ex) when (!produced && ex.Kind == LlmErrorKind.BadRequest)
                    {
                        if (!completionTokens && string.Equals(ex.Parameter, "max_tokens", StringComparison.OrdinalIgnoreCase))
                        {
                            completionTokens = true;
                            Diag.Info("OpenAI", "Сервер не принял max_tokens, повторяю с max_completion_tokens.");
                        }
                        else if (effort is not null && index < efforts.Length - 1)
                        {
                            index++;
                            Diag.Info("OpenAI", $"Модель не приняла уровень рассуждения «{effort}», пробую следующий.");
                        }
                        else
                        {
                            throw;
                        }

                        retry = true;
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

            if (!retry)
            {
                _working[key] = (index, completionTokens);
                yield break;
            }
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
        bool completionTokens,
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
        if (completionTokens)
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

            string? body = null;
            try
            {
                body = raw?.Content?.ToString();
            }
            catch (InvalidOperationException)
            {
                // Тело ответа уже прочитано или недоступно: обойдёмся кодом статуса.
            }

            return ProviderSupport.FromResponse(
                result.Status,
                retryAfter,
                DisplayName,
                body,
                _isOfficial ? "platform.openai.com/settings/organization/billing" : "в личном кабинете сервиса");
        }

        return exception is ClientResultException || ProviderSupport.IsNetworkFailure(exception)
            ? ProviderSupport.Network(DisplayName)
            : new LlmException(LlmErrorKind.Unknown, $"{DisplayName}: не удалось обработать ответ сервера.");
    }
}
