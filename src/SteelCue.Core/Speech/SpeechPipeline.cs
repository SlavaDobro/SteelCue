using System.Threading.Channels;
using SteelCue.Core.Audio;
using SteelCue.Core.Conversation;
using SteelCue.Core.Diagnostics;

namespace SteelCue.Core.Speech;

public sealed record InterimTranscript(Speaker Speaker, long UtteranceId, string Text);

/// <summary>
/// Звук → сегменты → Whisper → реплики. Аудиопоток никогда не блокируется:
/// блоки идут через ограниченный канал, а промежуточные распознавания хранятся
/// в одном слоте «самое свежее» и уступают финальным.
/// </summary>
public sealed class SpeechPipeline : IAsyncDisposable
{
    private const int AudioQueueCapacity = 512;
    private const int MaxPendingFinals = 16;

    private readonly ITranscriber _transcriber;
    private readonly ConversationStore _store;
    private readonly Func<string?> _promptProvider;
    private readonly TimeProvider _time;
    private readonly Channel<AudioCommand> _audio;
    private readonly SemaphoreSlim _workSignal = new(0);
    private readonly object _gate = new();
    private readonly LinkedList<TranscriptionJob> _finals = new();
    private readonly Dictionary<AudioSourceKind, TranscriptionJob> _interims = [];
    private readonly Dictionary<AudioSourceKind, long> _completedUtterance = [];
    private readonly Dictionary<AudioSourceKind, SourceState> _sources;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _segmentLoop;
    private readonly Task _transcribeLoop;

    private volatile bool _paused;
    private int _busy;
    private int _remoteSpeaking;

    public SpeechPipeline(
        ITranscriber transcriber,
        ConversationStore store,
        SegmenterOptions segmenterOptions,
        Func<string?> promptProvider,
        TimeProvider? timeProvider = null)
    {
        _transcriber = transcriber;
        _store = store;
        _promptProvider = promptProvider;
        _time = timeProvider ?? TimeProvider.System;
        _audio = Channel.CreateBounded<AudioCommand>(new BoundedChannelOptions(AudioQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
        });

        var now = _time.GetUtcNow();
        _sources = new()
        {
            [AudioSourceKind.System] = new SourceState(new SpeechSegmenter(segmenterOptions), now),
            [AudioSourceKind.Microphone] = new SourceState(new SpeechSegmenter(segmenterOptions), now),
        };

        _segmentLoop = Task.Run(SegmentLoopAsync);
        _transcribeLoop = Task.Run(TranscribeLoopAsync);
    }

    public event Action<InterimTranscript>? InterimReceived;

    public event Action<TranscriptEntry>? EntryAdded;

    public event Action<bool>? RecognizingChanged;

    public event Action<string>? TranscriptionFailed;

    /// <summary>Собеседник начал говорить. Удобный момент, чтобы подготовить соединение с ИИ.</summary>
    public event Action? RemoteSpeechStarted;

    /// <summary>Собеседник говорит прямо сейчас (реплика ещё не закончена).</summary>
    public bool IsRemoteSpeaking => Volatile.Read(ref _remoteSpeaking) == 1;

    public bool IsPaused => _paused;

    /// <summary>Вызывается из потока захвата. Копирует данные и сразу возвращает управление.</summary>
    public void Push(AudioSourceKind source, ReadOnlyMemory<float> samples)
    {
        if (samples.IsEmpty)
        {
            return;
        }

        _audio.Writer.TryWrite(new AudioCommand(source, samples.ToArray(), null, false));
    }

    /// <summary>На паузе звук не анализируется, а начатая реплика дописывается.</summary>
    public Task SetPausedAsync(bool paused)
    {
        _paused = paused;
        return paused ? FlushAsync(TimeSpan.FromSeconds(1)) : Task.CompletedTask;
    }

    /// <summary>Завершает текущие реплики и ждёт их расшифровки.</summary>
    public async Task FlushAsync(TimeSpan timeout)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_audio.Writer.TryWrite(new AudioCommand(AudioSourceKind.System, [], completion, false)))
        {
            return;
        }

        await completion.Task.WaitAsync(timeout).ConfigureAwait(false);
    }

    public void ResetCurrentUtterances()
    {
        _audio.Writer.TryWrite(new AudioCommand(AudioSourceKind.System, [], null, true));
    }

    public async ValueTask DisposeAsync()
    {
        _audio.Writer.TryComplete();
        await _shutdown.CancelAsync().ConfigureAwait(false);
        _workSignal.Release();

        try
        {
            await Task.WhenAll(_segmentLoop, _transcribeLoop).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            Diag.Warn("Pipeline", "Остановка конвейера заняла больше ожидаемого.");
        }

        _shutdown.Dispose();
        _workSignal.Dispose();
    }

    private async Task SegmentLoopAsync()
    {
        try
        {
            await foreach (var command in _audio.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                if (command.Reset)
                {
                    foreach (var state in _sources.Values)
                    {
                        state.Segmenter.Reset();
                    }

                    UpdateSpeaking();
                }
                else if (command.Flush is { } flush)
                {
                    foreach (var (source, state) in _sources)
                    {
                        state.Segmenter.Flush(segment => Enqueue(source, state, segment));
                    }

                    UpdateSpeaking();
                    EnqueueFlushMarker(flush);
                }
                else
                {
                    var state = _sources[command.Source];
                    if (_paused)
                    {
                        state.Segmenter.Advance(command.Samples.Length);
                    }
                    else
                    {
                        var source = command.Source;
                        state.Segmenter.Process(command.Samples, segment => Enqueue(source, state, segment));
                        UpdateSpeaking();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Diag.Error("Pipeline", "Сбой цикла сегментации.", ex);
            TranscriptionFailed?.Invoke("Внутренняя ошибка обработки звука.");
        }
    }

    private void UpdateSpeaking()
    {
        var now = _sources[AudioSourceKind.System].Segmenter.IsSpeechActive ? 1 : 0;
        if (Interlocked.Exchange(ref _remoteSpeaking, now) == 0 && now == 1)
        {
            RemoteSpeechStarted?.Invoke();
        }
    }

    private void Enqueue(AudioSourceKind source, SourceState state, SpeechSegment segment)
    {
        var job = new TranscriptionJob(source, segment, state.StreamStart, null);
        var dropped = false;

        lock (_gate)
        {
            if (segment.IsFinal)
            {
                _interims.Remove(source);
                _finals.AddLast(job);

                while (CountFinals() > MaxPendingFinals)
                {
                    var oldest = _finals.First;
                    while (oldest is not null && oldest.Value.Flush is not null)
                    {
                        oldest = oldest.Next;
                    }

                    if (oldest is null)
                    {
                        break;
                    }

                    _finals.Remove(oldest);
                    dropped = true;
                }
            }
            else
            {
                _interims[source] = job;
            }
        }

        if (dropped)
        {
            Diag.Warn("Pipeline", "Распознавание не успевает: самый старый фрагмент пропущен.");
            TranscriptionFailed?.Invoke("Распознавание не успевает за речью. Выберите модель поменьше или GPU.");
        }

        _workSignal.Release();
    }

    private int CountFinals() => _finals.Count(j => j.Flush is null);

    private void EnqueueFlushMarker(TaskCompletionSource flush)
    {
        lock (_gate)
        {
            _finals.AddLast(new TranscriptionJob(AudioSourceKind.System, null, default, flush));
        }

        _workSignal.Release();
    }

    private TranscriptionJob? TakeNext()
    {
        lock (_gate)
        {
            if (_finals.First is { } first)
            {
                _finals.RemoveFirst();
                return first.Value;
            }

            foreach (var source in _interims.Keys.ToArray())
            {
                var job = _interims[source];
                _interims.Remove(source);
                if (job.Segment!.UtteranceId > _completedUtterance.GetValueOrDefault(source))
                {
                    return job;
                }
            }

            return null;
        }
    }

    private async Task TranscribeLoopAsync()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                await _workSignal.WaitAsync(_shutdown.Token).ConfigureAwait(false);

                while (TakeNext() is { } job)
                {
                    if (job.Flush is { } flush)
                    {
                        flush.TrySetResult();
                        continue;
                    }

                    await TranscribeAsync(job).ConfigureAwait(false);
                    _shutdown.Token.ThrowIfCancellationRequested();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            lock (_gate)
            {
                foreach (var pending in _finals)
                {
                    pending.Flush?.TrySetCanceled();
                }

                _finals.Clear();
                _interims.Clear();
            }
        }
    }

    private async Task TranscribeAsync(TranscriptionJob job)
    {
        var segment = job.Segment!;
        var isFinal = segment.IsFinal;
        var speaker = job.Source == AudioSourceKind.System ? Speaker.Remote : Speaker.Me;

        if (Interlocked.Increment(ref _busy) == 1)
        {
            RecognizingChanged?.Invoke(true);
        }

        try
        {
            var result = await _transcriber
                .TranscribeAsync(new TranscriptionRequest(segment.Samples, _promptProvider(), !isFinal), _shutdown.Token)
                .ConfigureAwait(false);

            var text = TranscriptFilter.Clean(result.Text);
            var usable = text.Length > 0 && !TranscriptFilter.IsNoise(text);

            if (!isFinal)
            {
                if (usable && segment.UtteranceId > ReadCompleted(job.Source))
                {
                    InterimReceived?.Invoke(new InterimTranscript(speaker, segment.UtteranceId, text));
                }

                return;
            }

            MarkCompleted(job.Source, segment.UtteranceId);
            if (!usable)
            {
                InterimReceived?.Invoke(new InterimTranscript(speaker, segment.UtteranceId, string.Empty));
                return;
            }

            var startedAt = job.StreamStart + SamplesToTime(segment.StartSample);
            var endedAt = job.StreamStart + SamplesToTime(segment.EndSample);
            var outcome = _store.TryAdd(speaker, text, startedAt, endedAt, result.Language, out var entry);

            InterimReceived?.Invoke(new InterimTranscript(speaker, segment.UtteranceId, string.Empty));
            if (outcome == AddResult.Added && entry is not null)
            {
                EntryAdded?.Invoke(entry);
            }
            else
            {
                Diag.Info("Pipeline", $"Фрагмент пропущен: {outcome}.");
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (isFinal)
            {
                MarkCompleted(job.Source, segment.UtteranceId);
            }

            Diag.Error("Whisper", "Ошибка распознавания фрагмента.", ex);
            TranscriptionFailed?.Invoke("Не удалось распознать фрагмент речи.");
        }
        finally
        {
            if (Interlocked.Decrement(ref _busy) == 0)
            {
                RecognizingChanged?.Invoke(false);
            }
        }
    }

    private long ReadCompleted(AudioSourceKind source)
    {
        lock (_gate)
        {
            return _completedUtterance.GetValueOrDefault(source);
        }
    }

    private void MarkCompleted(AudioSourceKind source, long utteranceId)
    {
        lock (_gate)
        {
            _completedUtterance[source] = Math.Max(_completedUtterance.GetValueOrDefault(source), utteranceId);
        }
    }

    private static TimeSpan SamplesToTime(long samples) =>
        TimeSpan.FromSeconds(samples / (double)SpeechAudio.SampleRate);

    private sealed record AudioCommand(AudioSourceKind Source, float[] Samples, TaskCompletionSource? Flush, bool Reset);

    private sealed record TranscriptionJob(
        AudioSourceKind Source,
        SpeechSegment? Segment,
        DateTimeOffset StreamStart,
        TaskCompletionSource? Flush);

    private sealed record SourceState(SpeechSegmenter Segmenter, DateTimeOffset StreamStart);
}
