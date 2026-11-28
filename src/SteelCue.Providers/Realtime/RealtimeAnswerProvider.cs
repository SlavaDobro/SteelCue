using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using SteelCue.Core.Llm;

namespace SteelCue.Providers.Realtime;

/// <summary>
/// Ответ в режиме Realtime: та же модель, что слушает разговор, отвечает текстом.
/// Модель уже слышала звук, поэтому ей отправляется только инструкция и расшифровка вопроса.
/// </summary>
public sealed class RealtimeAnswerProvider : ILlmProvider
{
    private const string Name = "OpenAI Realtime";
    private static readonly TimeSpan CancelWait = TimeSpan.FromSeconds(2);

    private readonly RealtimeHub _hub;
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);

    public RealtimeAnswerProvider(RealtimeHub hub)
    {
        _hub = hub;
    }

    public string Id => "openai-realtime";

    public string DisplayName => Name;

    public LlmProviderTraits Traits { get; } = new(RequiresApiKey: false, RequiresEndpoint: false);

    public string? SuggestedModel => null;

    public Task<IReadOnlyList<LlmModelInfo>> ListModelsAsync(LlmConnection connection, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<LlmModelInfo>>([]);

    public async IAsyncEnumerable<LlmStreamItem> StreamAsync(
        LlmConnection connection,
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var client = _hub.Current
                     ?? throw new LlmException(LlmErrorKind.NotConfigured,
                         "Нажмите «Начать»: в режиме Realtime ответ строится по живой сессии.");

        // У сессии может быть только один активный ответ.
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        var output = Channel.CreateUnbounded<LlmStreamItem>(new UnboundedChannelOptions { SingleReader = true });
        string? responseId = null;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnCreated(string id) => Interlocked.CompareExchange(ref responseId, id, null);

        void OnDelta(string? id, string text)
        {
            if (id is null || id == Volatile.Read(ref responseId))
            {
                output.Writer.TryWrite(LlmStreamItem.Delta(text));
            }
        }

        void OnDone(string? id, string status)
        {
            if (id is not null && Volatile.Read(ref responseId) is { } mine && id != mine)
            {
                return;
            }

            done.TrySetResult();
            switch (status)
            {
                case "completed":
                    output.Writer.TryWrite(LlmStreamItem.Done(LlmFinishReason.Completed));
                    output.Writer.TryComplete();
                    break;
                case "incomplete":
                    output.Writer.TryWrite(LlmStreamItem.Done(LlmFinishReason.Truncated));
                    output.Writer.TryComplete();
                    break;
                case "cancelled":
                    // Если отмену запросили мы, этот результат уже не читается.
                    output.Writer.TryComplete(new LlmException(LlmErrorKind.Unknown, $"{Name}: ответ прерван сервером."));
                    break;
                default:
                    output.Writer.TryComplete(new LlmException(LlmErrorKind.ServerError, $"{Name}: ответ не получен ({status})."));
                    break;
            }
        }

        void OnError(string code, string message)
        {
            if (Volatile.Read(ref responseId) is null)
            {
                done.TrySetResult();
                output.Writer.TryComplete(MapError(code));
            }
        }

        void OnClosed(LlmException reason)
        {
            done.TrySetResult();
            output.Writer.TryComplete(reason);
        }

        client.ResponseCreated += OnCreated;
        client.ResponseTextDelta += OnDelta;
        client.ResponseDone += OnDone;
        client.ServerError += OnError;
        client.Closed += OnClosed;

        using var watchdog = new StreamWatchdog(request.IdleTimeout, cancellationToken);
        try
        {
            foreach (var image in request.Images ?? [])
            {
                await client.AddImageAsync(image.ToDataUri(), cancellationToken).ConfigureAwait(false);
            }

            await client.CreateResponseAsync(BuildInstructions(request), cancellationToken).ConfigureAwait(false);

            var reader = output.Reader;
            while (true)
            {
                bool hasItem;
                try
                {
                    hasItem = await reader.WaitToReadAsync(watchdog.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (watchdog.TimedOut)
                {
                    throw ProviderSupport.Timeout_(Name);
                }

                if (!hasItem)
                {
                    break;
                }

                while (reader.TryRead(out var item))
                {
                    watchdog.Touch();
                    yield return item;
                }
            }
        }
        finally
        {
            if (!done.Task.IsCompleted && client.IsOpen)
            {
                // Отменяем ответ на сервере и ждём подтверждения, иначе следующий запрос получит отказ.
                try
                {
                    await client.CancelResponseAsync(CancellationToken.None).ConfigureAwait(false);
                    await done.Task.WaitAsync(CancelWait).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is LlmException or TimeoutException)
                {
                }
            }

            client.ResponseCreated -= OnCreated;
            client.ResponseTextDelta -= OnDelta;
            client.ResponseDone -= OnDone;
            client.ServerError -= OnError;
            client.Closed -= OnClosed;
            _oneAtATime.Release();
        }
    }

    /// <summary>Инструкция ответа: правила, контекст встречи и расшифровка вопроса.</summary>
    internal static string BuildInstructions(LlmRequest request)
    {
        var builder = new StringBuilder(request.SystemPrompt);
        if (!string.IsNullOrWhiteSpace(request.StableContext))
        {
            builder.Append("\n\n").Append(request.StableContext);
        }

        builder.Append("\n\nЗвук разговора — это речь собеседника пользователя. Ты подсказываешь пользователю, а не отвечаешь собеседнику сам.");
        builder.Append("\n\n").Append(request.UserPrompt);
        return builder.ToString();
    }

    private static LlmException MapError(string code) => code switch
    {
        "invalid_api_key" => new LlmException(LlmErrorKind.InvalidKey, $"{Name}: неверный API-ключ."),
        "insufficient_quota" => new LlmException(LlmErrorKind.QuotaExceeded,
            $"{Name}: на счёте API закончились средства. Пополните баланс: platform.openai.com/settings/organization/billing"),
        "rate_limit_exceeded" => new LlmException(LlmErrorKind.RateLimited, $"{Name}: слишком много запросов подряд. Подождите немного."),
        "conversation_already_has_active_response" => new LlmException(LlmErrorKind.BadRequest, $"{Name}: предыдущий ответ ещё не завершён."),
        _ => new LlmException(LlmErrorKind.BadRequest, $"{Name}: сервер отклонил запрос ({code})."),
    };
}
