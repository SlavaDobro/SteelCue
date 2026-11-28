using System.Text;
using System.Threading.Channels;
using SteelCue.Core.Conversation;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Llm;

namespace SteelCue.Core.Hints;

public enum HintTrigger
{
    Manual,
    Auto,
}

public enum HintRequestOutcome
{
    Queued,
    NoQuestion,
    AlreadyAnswered,
    AlreadyRunning,
    NotAQuestion,
    AutoBlocked,
}

public sealed record HintRuntime(
    ILlmProvider Provider,
    LlmConnection Connection,
    string Model,
    int MaxOutputTokens,
    TimeSpan IdleTimeout,
    MeetingContext Meeting,
    bool PreferFast = false,
    ReasoningLevel Reasoning = ReasoningLevel.Auto);

public sealed record HintStarted(long RunId, HintTrigger Trigger, string Question);

public sealed record HintFinished(long RunId, bool Truncated);

public sealed record HintFailed(long RunId, LlmErrorKind Kind, string Message);

public sealed record HintOptions
{
    public TimeSpan TurnMergeGap { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>Сколько ждать продолжения после конца реплики в автоматическом режиме.</summary>
    public TimeSpan AutoSettleDelay { get; init; } = TimeSpan.FromSeconds(0.5);

    /// <summary>Реплика закончилась знаком вопроса: ждём продолжения совсем недолго.</summary>
    public TimeSpan QuestionMarkDelay { get; init; } = TimeSpan.FromMilliseconds(150);

    public TimeSpan DefaultRateLimitPause { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Управляет генерацией. Одновременно идёт один запрос, ожидать может максимум один:
/// новый вопрос отменяет текущий ответ, поэтому очередь не растёт.
/// </summary>
public sealed class HintOrchestrator : IAsyncDisposable
{
    private readonly ConversationStore _store;
    private readonly Func<HintRuntime> _runtimeFactory;
    private readonly Func<bool> _isRemoteSpeaking;
    private readonly TimeProvider _time;
    private readonly Channel<PendingHint> _requests = Channel.CreateBounded<PendingHint>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private readonly ITimer _settleTimer;
    private readonly Task _loop;

    private HintOptions _options;
    private PendingHint? _active;
    private CancellationTokenSource? _activeCts;
    private long _latestSequence;
    private long _nextRunId = 1;
    private long _answeredThrough;
    private long _autoAttemptedThrough;
    private DateTimeOffset _autoBlockedUntil = DateTimeOffset.MinValue;
    private bool _authBlocked;
    private bool _autoEnabled;

    public HintOrchestrator(
        ConversationStore store,
        Func<HintRuntime> runtimeFactory,
        Func<bool> isRemoteSpeaking,
        HintOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _store = store;
        _runtimeFactory = runtimeFactory;
        _isRemoteSpeaking = isRemoteSpeaking;
        _options = options ?? new HintOptions();
        _time = timeProvider ?? TimeProvider.System;
        _settleTimer = _time.CreateTimer(_ => OnSettled(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _store.Cleared += OnStoreCleared;
        _loop = Task.Run(RunLoopAsync);
    }

    public event Action<HintStarted>? Started;

    public event Action<long, string>? Delta;

    public event Action<HintFinished>? Finished;

    public event Action<HintFailed>? Failed;

    public event Action<long>? Cancelled;

    public event Action<HintRequestOutcome>? AutoSkipped;

    public bool AutoEnabled
    {
        get => Volatile.Read(ref _autoEnabled);
        set
        {
            Volatile.Write(ref _autoEnabled, value);
            if (!value)
            {
                _settleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
    }

    public bool IsGenerating
    {
        get
        {
            lock (_gate)
            {
                return _active is not null;
            }
        }
    }

    public void Configure(HintOptions options)
    {
        lock (_gate)
        {
            _options = options;
        }
    }

    /// <summary>После смены ключа или модели снова разрешаем автоматические запросы.</summary>
    public void ResetProviderBlocks()
    {
        lock (_gate)
        {
            _authBlocked = false;
            _autoBlockedUntil = DateTimeOffset.MinValue;
        }
    }

    /// <summary>Вызывается при появлении законченной реплики.</summary>
    public void NotifyEntry(TranscriptEntry entry)
    {
        if (entry.Speaker == Speaker.Remote && AutoEnabled)
        {
            HintOptions options;
            lock (_gate)
            {
                options = _options;
            }

            var delay = entry.Text.TrimEnd().EndsWith('?') && options.QuestionMarkDelay < options.AutoSettleDelay
                ? options.QuestionMarkDelay
                : options.AutoSettleDelay;
            _settleTimer.Change(delay, Timeout.InfiniteTimeSpan);
        }
    }

    public HintRequestOutcome RequestManual(bool force = false) => Submit(HintTrigger.Manual, force);

    /// <summary>
    /// Быстрое действие: уточняющие вопросы, итог, свой вопрос или анализ экрана.
    /// Как и обычная подсказка, заменяет текущую генерацию, а не встаёт в очередь.
    /// </summary>
    public HintRequestOutcome RequestAction(HintAsk ask)
    {
        if (ask.Kind == HintKind.Answer)
        {
            return RequestManual();
        }

        HintOptions options;
        lock (_gate)
        {
            options = _options;
        }

        var turn = _store.GetLastTurn(options.TurnMergeGap);
        var needsConversation = ask.Kind is HintKind.FollowUps or HintKind.Recap;
        if ((needsConversation && turn is null)
            || (ask.Kind == HintKind.Custom && string.IsNullOrWhiteSpace(ask.Question))
            || (ask.Kind == HintKind.Screen && ask.Screenshot is null))
        {
            return HintRequestOutcome.NoQuestion;
        }

        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            _requests.Writer.TryWrite(new PendingHint(++_latestSequence, HintTrigger.Manual, turn, ask));
            toCancel = _activeCts;
        }

        TryCancel(toCancel);
        return HintRequestOutcome.Queued;
    }

    public void CancelCurrent()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _latestSequence++;
            cts = _activeCts;
        }

        TryCancel(cts);
    }

    public async ValueTask DisposeAsync()
    {
        _store.Cleared -= OnStoreCleared;
        await _settleTimer.DisposeAsync().ConfigureAwait(false);
        _requests.Writer.TryComplete();
        await _shutdown.CancelAsync().ConfigureAwait(false);

        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            Diag.Warn("Hints", "Остановка генерации заняла больше ожидаемого.");
        }

        _shutdown.Dispose();
    }

    private void OnStoreCleared()
    {
        lock (_gate)
        {
            _answeredThrough = 0;
            _autoAttemptedThrough = 0;
        }

        _settleTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        CancelCurrent();
    }

    private void OnSettled()
    {
        if (!AutoEnabled)
        {
            return;
        }

        if (_isRemoteSpeaking())
        {
            // Собеседник продолжает говорить: длинный вопрос ещё не закончен.
            HintOptions options;
            lock (_gate)
            {
                options = _options;
            }

            _settleTimer.Change(options.AutoSettleDelay, Timeout.InfiniteTimeSpan);
            return;
        }

        var outcome = Submit(HintTrigger.Auto, force: false);
        if (outcome is not (HintRequestOutcome.Queued or HintRequestOutcome.AlreadyRunning))
        {
            AutoSkipped?.Invoke(outcome);
        }
    }

    private HintRequestOutcome Submit(HintTrigger trigger, bool force)
    {
        HintOptions options;
        lock (_gate)
        {
            options = _options;
        }

        var turn = _store.GetLastTurn(options.TurnMergeGap);
        if (turn is null)
        {
            return HintRequestOutcome.NoQuestion;
        }

        if (trigger == HintTrigger.Auto
            && (turn.Speaker != Speaker.Remote || !QuestionDetector.LooksLikeQuestion(turn.Text)))
        {
            return HintRequestOutcome.NotAQuestion;
        }

        CancellationTokenSource? toCancel;
        lock (_gate)
        {
            if (trigger == HintTrigger.Auto)
            {
                if (_authBlocked || _time.GetUtcNow() < _autoBlockedUntil)
                {
                    return HintRequestOutcome.AutoBlocked;
                }

                if (turn.LastEntryId <= _autoAttemptedThrough)
                {
                    return HintRequestOutcome.AlreadyAnswered;
                }
            }

            if (!force && turn.LastEntryId <= _answeredThrough)
            {
                return HintRequestOutcome.AlreadyAnswered;
            }

            if (!force
                && _active is { Ask.Kind: HintKind.Answer } active
                && active.Turn?.Key == turn.Key
                && active.Sequence == _latestSequence)
            {
                return HintRequestOutcome.AlreadyRunning;
            }

            if (trigger == HintTrigger.Auto)
            {
                _autoAttemptedThrough = turn.LastEntryId;
            }

            var pending = new PendingHint(++_latestSequence, trigger, turn, HintAsk.Answer);
            _requests.Writer.TryWrite(pending);
            toCancel = _activeCts;
        }

        TryCancel(toCancel);
        return HintRequestOutcome.Queued;
    }

    private async Task RunLoopAsync()
    {
        try
        {
            await foreach (var pending in _requests.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
                long runId;
                lock (_gate)
                {
                    if (pending.Sequence != _latestSequence)
                    {
                        continue;
                    }

                    _active = pending;
                    _activeCts = cts;
                    runId = _nextRunId++;
                }

                try
                {
                    await GenerateAsync(runId, pending, cts.Token).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate)
                    {
                        _active = null;
                        _activeCts = null;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task GenerateAsync(long runId, PendingHint pending, CancellationToken cancellationToken)
    {
        var started = false;
        try
        {
            var runtime = _runtimeFactory();
            var prompt = PromptBuilder.BuildFor(pending.Ask, _store.Snapshot(), pending.Turn, runtime.Meeting);
            var request = new LlmRequest(
                runtime.Model,
                prompt.SystemPrompt,
                prompt.StableContext,
                prompt.UserPrompt,
                runtime.MaxOutputTokens,
                runtime.IdleTimeout,
                runtime.PreferFast,
                pending.Ask.Screenshot is { } screenshot ? [screenshot] : null,
                runtime.Reasoning);

            Started?.Invoke(new HintStarted(runId, pending.Trigger, PromptBuilder.Describe(pending.Ask, pending.Turn)));
            started = true;
            Diag.Info("Hints", $"Запрос #{runId}: {pending.Trigger}/{pending.Ask.Kind}, провайдер {runtime.Provider.Id}.");

            var truncated = false;
            var produced = new StringBuilder();
            await foreach (var item in runtime.Provider
                               .StreamAsync(runtime.Connection, request, cancellationToken)
                               .ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (item.Text is { Length: > 0 } text)
                {
                    produced.Append(text);
                    Delta?.Invoke(runId, text);
                }

                if (item.Finish == LlmFinishReason.Truncated)
                {
                    truncated = true;
                }
            }

            if (produced.Length == 0)
            {
                throw new LlmException(LlmErrorKind.Unknown, "Модель вернула пустой ответ.");
            }

            lock (_gate)
            {
                if (pending.Ask.Kind == HintKind.Answer && pending.Turn is { } answered)
                {
                    _answeredThrough = Math.Max(_answeredThrough, answered.LastEntryId);
                }
            }

            Diag.Info("Hints", $"Запрос #{runId} завершён.");
            Finished?.Invoke(new HintFinished(runId, truncated));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Diag.Info("Hints", $"Запрос #{runId} отменён.");
            if (started)
            {
                Cancelled?.Invoke(runId);
            }
        }
        catch (LlmException ex)
        {
            ApplyProviderBlock(ex);
            Diag.Warn("Hints", $"Запрос #{runId}: {ex.Kind}, HTTP {ex.StatusCode?.ToString() ?? "-"}.");
            Failed?.Invoke(new HintFailed(runId, ex.Kind, ex.Message));
        }
        catch (Exception ex)
        {
            Diag.Error("Hints", $"Запрос #{runId}: непредвиденная ошибка.", ex);
            Failed?.Invoke(new HintFailed(runId, LlmErrorKind.Unknown, "Непредвиденная ошибка при генерации ответа."));
        }
    }

    private void ApplyProviderBlock(LlmException exception)
    {
        lock (_gate)
        {
            switch (exception.Kind)
            {
                case LlmErrorKind.InvalidKey or LlmErrorKind.QuotaExceeded or LlmErrorKind.Forbidden or LlmErrorKind.NotConfigured or LlmErrorKind.ModelNotFound:
                    _authBlocked = true;
                    break;
                case LlmErrorKind.RateLimited:
                    _autoBlockedUntil = _time.GetUtcNow() + (exception.RetryAfter ?? _options.DefaultRateLimitPause);
                    break;
            }
        }
    }

    private static void TryCancel(CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private sealed record PendingHint(long Sequence, HintTrigger Trigger, ConversationTurn? Turn, HintAsk Ask);
}
