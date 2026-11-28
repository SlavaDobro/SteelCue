using System.Runtime.CompilerServices;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta;
using Anthropic.Models.Beta.Messages;
using SteelCue.Core.Llm;

namespace SteelCue.Providers;

/// <summary>Claude через официальный SDK Anthropic.</summary>
public sealed class AnthropicProvider : ILlmProvider
{
    private const string Name = "Anthropic";
    private const string OfficialBaseUrl = "https://api.anthropic.com";

    public string Id => "anthropic";

    public string DisplayName => "Anthropic Claude";

    public LlmProviderTraits Traits { get; } = new(RequiresApiKey: true, RequiresEndpoint: false);

    public string? SuggestedModel => "claude-opus-5-5";

    public async Task<IReadOnlyList<LlmModelInfo>> ListModelsAsync(LlmConnection connection, CancellationToken cancellationToken)
    {
        var client = CreateClient(connection, TimeSpan.FromSeconds(20));
        try
        {
            var result = new List<LlmModelInfo>();
            var page = await client.Models.List(cancellationToken: cancellationToken).ConfigureAwait(false);
            await foreach (var model in page.Paginate(cancellationToken).ConfigureAwait(false))
            {
                result.Add(new LlmModelInfo(model.ID, model.DisplayName));
            }

            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not LlmException)
        {
            throw Map(ex);
        }
    }

    public Task WarmUpAsync(LlmConnection connection, CancellationToken cancellationToken) =>
        ProviderSupport.WarmUpAsync(new Uri(ResolveBaseUrl(connection)), cancellationToken);

    public async IAsyncEnumerable<LlmStreamItem> StreamAsync(
        LlmConnection connection,
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var fast = request.PreferFast && SupportsFastMode(request.Model);
        while (true)
        {
            var produced = false;
            var retryStandard = false;
            var enumerator = StreamOnceAsync(connection, request, fast, cancellationToken).GetAsyncEnumerator(cancellationToken);
            await using (enumerator.ConfigureAwait(false))
            {
                while (true)
                {
                    bool hasNext;
                    try
                    {
                        hasNext = await enumerator.MoveNextAsync().ConfigureAwait(false);
                    }
                    catch (LlmException ex) when (fast && !produced && ex.Kind == LlmErrorKind.RateLimited)
                    {
                        // У быстрого режима свой лимит: при его исчерпании отвечаем на обычной скорости.
                        retryStandard = true;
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

            if (!retryStandard)
            {
                yield break;
            }

            fast = false;
        }
    }

    private async IAsyncEnumerable<LlmStreamItem> StreamOnceAsync(
        LlmConnection connection,
        LlmRequest request,
        bool fast,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var client = CreateClient(connection, request.IdleTimeout);
        var parameters = BuildParameters(request, fast);

        using var watchdog = new StreamWatchdog(request.IdleTimeout, cancellationToken);
        var finish = LlmFinishReason.Completed;
        var enumerator = client.Beta.Messages.CreateStreaming(parameters, watchdog.Token).GetAsyncEnumerator(watchdog.Token);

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

                // Любое событие, включая блоки размышлений, означает, что соединение живо.
                watchdog.Touch();
                var streamEvent = enumerator.Current;

                if (streamEvent.TryPickContentBlockDelta(out var blockDelta)
                    && blockDelta.Delta.TryPickText(out var text)
                    && !string.IsNullOrEmpty(text.Text))
                {
                    yield return LlmStreamItem.Delta(text.Text);
                }
                else if (streamEvent.TryPickDelta(out var messageDelta) && messageDelta.Delta.StopReason is { } stopReason)
                {
                    var reason = stopReason.Raw();
                    if (reason == "refusal")
                    {
                        throw new LlmException(LlmErrorKind.Refused, "Claude отказался отвечать на этот запрос.");
                    }

                    if (reason == "max_tokens")
                    {
                        finish = LlmFinishReason.Truncated;
                    }
                }
            }
        }

        yield return LlmStreamItem.Done(finish);
    }

    internal static MessageCreateParams BuildParameters(LlmRequest request, bool fast = false)
    {
        var content = new List<BetaContentBlockParam>();
        if (!string.IsNullOrEmpty(request.StableContext))
        {
            // Тема и справка меняются редко: длинный блок кешируем.
            content.Add(new BetaTextBlockParam
            {
                Text = request.StableContext,
                CacheControl = new BetaCacheControlEphemeral(),
            });
        }

        foreach (var image in request.Images ?? [])
        {
            content.Add(new BetaImageBlockParam
            {
                Source = new BetaBase64ImageSource
                {
                    Data = Convert.ToBase64String(image.Data),
                    MediaType = image.MediaType == "image/png" ? MediaType.ImagePng : MediaType.ImageJpeg,
                },
            });
        }

        content.Add(new BetaTextBlockParam { Text = request.UserPrompt });

        var parameters = new MessageCreateParams
        {
            Model = request.Model,
            MaxTokens = request.MaxOutputTokens,
            System = request.SystemPrompt,
            Messages = [new BetaUserMessageParam { Content = content }],
        };

        // Необязательные поля задаём только когда они нужны: SDK сериализует явный null.
        if (SupportsEffort(request.Model))
        {
            // Подсказка нужна быстро: низкое усилие сокращает задержку.
            parameters = parameters with { OutputConfig = new BetaOutputConfig { Effort = Effort.Low } };
        }

        if (SupportsServerFallback(request.Model))
        {
            parameters = parameters with
            {
                Betas = [AnthropicBeta.ServerSideFallback2026_07_01],
                Fallbacks = new BetaFallbacksParam(new Default()),
            };
        }

        if (fast)
        {
            parameters = parameters with { Speed = Speed.Fast };
        }

        return parameters;
    }

    internal static bool SupportsFastMode(string model) =>
        model.StartsWith("claude-opus-5-5", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("claude-fable-5-2", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("claude-mythos-5-2", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Адрес задаётся явно: иначе SDK возьмёт ANTHROPIC_BASE_URL из окружения,
    /// и ключ с текстом разговора могли бы уйти на посторонний сервер.
    /// </summary>
    internal static string ResolveBaseUrl(LlmConnection connection) =>
        connection.Endpoint?.ToString().TrimEnd('/') ?? OfficialBaseUrl;

    internal static bool SupportsEffort(string model) =>
        model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase)
        && !model.StartsWith("claude-3", StringComparison.OrdinalIgnoreCase)
        && !model.StartsWith("claude-haiku-4", StringComparison.OrdinalIgnoreCase)
        && !model.StartsWith("claude-sonnet-4-0", StringComparison.OrdinalIgnoreCase)
        && !model.StartsWith("claude-sonnet-4-5", StringComparison.OrdinalIgnoreCase)
        && !model.StartsWith("claude-opus-4-0", StringComparison.OrdinalIgnoreCase)
        && !model.StartsWith("claude-opus-4-1", StringComparison.OrdinalIgnoreCase);

    internal static bool SupportsServerFallback(string model) =>
        model.StartsWith("claude-opus-5", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("claude-fable-5", StringComparison.OrdinalIgnoreCase)
        || model.StartsWith("claude-sonnet-5-5", StringComparison.OrdinalIgnoreCase);

    private static AnthropicClient CreateClient(LlmConnection connection, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(connection.ApiKey))
        {
            throw new LlmException(LlmErrorKind.NotConfigured, "Добавьте API-ключ Anthropic в настройках.");
        }

        return new AnthropicClient
        {
            ApiKey = connection.ApiKey,
            BaseUrl = ResolveBaseUrl(connection),
            HttpClient = ProviderSupport.Http,
            MaxRetries = 1,
            Timeout = timeout,
        };
    }

    private static LlmException Map(Exception exception)
    {
        switch (exception)
        {
            case LlmException llm:
                return llm;
            case AnthropicApiException api:
                // SDK сам учитывает Retry-After при повторе и не отдаёт заголовок наружу.
                return ProviderSupport.FromResponse((int)api.StatusCode, null, Name, api.ResponseBody, "platform.claude.com → Billing");
            case AnthropicIOException:
                return ProviderSupport.Network(Name);
        }

        return ProviderSupport.IsNetworkFailure(exception)
            ? ProviderSupport.Network(Name)
            : new LlmException(LlmErrorKind.Unknown, $"{Name}: не удалось обработать ответ сервера.");
    }
}
