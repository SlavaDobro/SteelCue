using SteelCue.Core.Audio;
using SteelCue.Core.Conversation;
using SteelCue.Core.Diagnostics;

namespace SteelCue.Core.Speech;

public enum SessionState
{
    Stopped,
    Loading,
    Listening,
    Paused,
    Stopping,
}

public sealed record SessionConfig(CaptureOptions Capture, SegmenterOptions Segmenter);

/// <summary>Жизненный цикл сессии: «Начать», «Пауза», «Остановить».</summary>
public sealed class SessionController : IAsyncDisposable
{
    private readonly IAudioCapture _capture;
    private readonly Func<CancellationToken, Task<ITranscriber>> _getTranscriber;
    private readonly ConversationStore _store;
    private readonly Func<string?> _promptProvider;
    private readonly Func<SessionConfig> _configProvider;
    private readonly SemaphoreSlim _transition = new(1, 1);

    private volatile SpeechPipeline? _pipeline;
    private CancellationTokenSource? _startCts;
    private volatile SessionState _state = SessionState.Stopped;

    public SessionController(
        IAudioCapture capture,
        Func<CancellationToken, Task<ITranscriber>> getTranscriber,
        ConversationStore store,
        Func<string?> promptProvider,
        Func<SessionConfig> configProvider)
    {
        _capture = capture;
        _getTranscriber = getTranscriber;
        _store = store;
        _promptProvider = promptProvider;
        _configProvider = configProvider;

        _capture.SamplesAvailable += OnSamples;
        _capture.LevelChanged += (source, level) => LevelChanged?.Invoke(source, level);
        _capture.HealthChanged += (source, health, message) => HealthChanged?.Invoke(source, health, message);
    }

    public event Action<SessionState>? StateChanged;

    public event Action<AudioSourceKind, float>? LevelChanged;

    public event Action<AudioSourceKind, CaptureHealth, string?>? HealthChanged;

    public event Action<InterimTranscript>? InterimReceived;

    public event Action<TranscriptEntry>? EntryAdded;

    public event Action<bool>? RecognizingChanged;

    public event Action<string>? SpeechError;

    public event Action<string>? SessionError;

    public event Action? RemoteSpeechStarted;

    public SessionState State => _state;

    public bool IsRemoteSpeaking => _pipeline?.IsRemoteSpeaking ?? false;

    public async Task StartAsync()
    {
        await _transition.WaitAsync().ConfigureAwait(false);
        SpeechPipeline? pipeline = null;
        try
        {
            if (_state != SessionState.Stopped)
            {
                return;
            }

            SetState(SessionState.Loading);
            using var cts = new CancellationTokenSource();
            Volatile.Write(ref _startCts, cts);

            var config = _configProvider();
            var transcriber = await _getTranscriber(cts.Token).ConfigureAwait(false);

            pipeline = new SpeechPipeline(transcriber, _store, config.Segmenter, _promptProvider);
            pipeline.InterimReceived += OnInterim;
            pipeline.EntryAdded += OnEntry;
            pipeline.RecognizingChanged += OnRecognizing;
            pipeline.TranscriptionFailed += OnSpeechError;
            pipeline.RemoteSpeechStarted += OnRemoteSpeechStarted;
            _pipeline = pipeline;

            await _capture.StartAsync(config.Capture, cts.Token).ConfigureAwait(false);
            cts.Token.ThrowIfCancellationRequested();
            SetState(SessionState.Listening);
            Diag.Info("Session", "Сессия запущена.");
        }
        catch (OperationCanceledException)
        {
            await CleanupAsync(pipeline).ConfigureAwait(false);
            SetState(SessionState.Stopped);
        }
        catch (Exception ex)
        {
            Diag.Error("Session", "Не удалось запустить сессию.", ex);
            await CleanupAsync(pipeline).ConfigureAwait(false);
            SetState(SessionState.Stopped);
            SessionError?.Invoke(DescribeStartFailure(ex));
        }
        finally
        {
            Volatile.Write(ref _startCts, null);
            _transition.Release();
        }
    }

    public async Task TogglePauseAsync()
    {
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_pipeline is not { } pipeline)
            {
                return;
            }

            if (_state == SessionState.Listening)
            {
                await SafeFlush(() => pipeline.SetPausedAsync(true)).ConfigureAwait(false);
                SetState(SessionState.Paused);
            }
            else if (_state == SessionState.Paused)
            {
                await pipeline.SetPausedAsync(false).ConfigureAwait(false);
                SetState(SessionState.Listening);
            }
        }
        finally
        {
            _transition.Release();
        }
    }

    public async Task StopAsync()
    {
        try
        {
            Volatile.Read(ref _startCts)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state is SessionState.Stopped)
            {
                return;
            }

            SetState(SessionState.Stopping);
            await _capture.StopAsync().ConfigureAwait(false);

            if (_pipeline is { } pipeline)
            {
                await SafeFlush(() => pipeline.FlushAsync(TimeSpan.FromSeconds(4))).ConfigureAwait(false);
            }

            await CleanupAsync(_pipeline).ConfigureAwait(false);
            SetState(SessionState.Stopped);
            Diag.Info("Session", "Сессия остановлена.");
        }
        finally
        {
            _transition.Release();
        }
    }

    /// <summary>Дописывает начатую реплику перед запросом подсказки.</summary>
    public async Task FlushAsync(TimeSpan timeout)
    {
        if (_pipeline is { } pipeline && _state == SessionState.Listening)
        {
            await SafeFlush(() => pipeline.FlushAsync(timeout)).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await _capture.DisposeAsync().ConfigureAwait(false);
        _transition.Dispose();
    }

    private static async Task SafeFlush(Func<Task> flush)
    {
        try
        {
            await flush().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            Diag.Warn("Session", "Расшифровка последней реплики не успела завершиться.");
        }
    }

    private async Task CleanupAsync(SpeechPipeline? pipeline)
    {
        _pipeline = null;
        try
        {
            await _capture.StopAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Diag.Error("Session", "Ошибка остановки захвата.", ex);
        }

        if (pipeline is null)
        {
            return;
        }

        pipeline.InterimReceived -= OnInterim;
        pipeline.EntryAdded -= OnEntry;
        pipeline.RecognizingChanged -= OnRecognizing;
        pipeline.TranscriptionFailed -= OnSpeechError;
        pipeline.RemoteSpeechStarted -= OnRemoteSpeechStarted;
        await pipeline.DisposeAsync().ConfigureAwait(false);
        RecognizingChanged?.Invoke(false);
    }

    private void OnSamples(AudioSourceKind source, ReadOnlyMemory<float> samples) => _pipeline?.Push(source, samples);

    private void OnInterim(InterimTranscript interim) => InterimReceived?.Invoke(interim);

    private void OnEntry(TranscriptEntry entry) => EntryAdded?.Invoke(entry);

    private void OnRecognizing(bool value) => RecognizingChanged?.Invoke(value);

    private void OnSpeechError(string message) => SpeechError?.Invoke(message);

    private void OnRemoteSpeechStarted() => RemoteSpeechStarted?.Invoke();

    private void SetState(SessionState state)
    {
        _state = state;
        StateChanged?.Invoke(state);
    }

    private static string DescribeStartFailure(Exception exception) => exception switch
    {
        FileNotFoundException => "Модель Whisper не установлена. Скачайте её в настройках.",
        OutOfMemoryException => "Недостаточно памяти для модели. Выберите модель поменьше.",
        DllNotFoundException => "Не удалось загрузить библиотеку Whisper.",
        _ => "Не удалось начать прослушивание. Подробности в журнале.",
    };
}
