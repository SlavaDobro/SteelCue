using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using SteelCue.Core.Audio;
using SteelCue.Core.Conversation;
using SteelCue.Core.Hints;
using SteelCue.Core.Llm;
using SteelCue.Core.Speech;

namespace SteelCue.Tests;

internal sealed class ScriptedProvider : ILlmProvider
{
    public ConcurrentQueue<LlmRequest> Requests { get; } = new();

    public Func<LlmRequest, CancellationToken, Task>? Gate { get; set; }

    public Exception? Failure { get; set; }

    public string Id => "scripted";

    public string DisplayName => "Scripted";

    public LlmProviderTraits Traits { get; } = new(false, false);

    public string? SuggestedModel => "m";

    public Task<IReadOnlyList<LlmModelInfo>> ListModelsAsync(LlmConnection connection, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<LlmModelInfo>>([]);

    public async IAsyncEnumerable<LlmStreamItem> StreamAsync(
        LlmConnection connection,
        LlmRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        yield return LlmStreamItem.Delta("начало ");

        if (Gate is { } gate)
        {
            await gate(request, cancellationToken);
        }

        if (Failure is { } failure)
        {
            throw failure;
        }

        yield return LlmStreamItem.Delta("конец");
        yield return LlmStreamItem.Done(LlmFinishReason.Completed);
    }
}

public class OrchestratorTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow;
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Streams_answer_and_does_not_resend_same_question()
    {
        var (store, provider, hints) = Create();
        await using var _ = hints;
        var finished = Signal<HintFinished>(h => hints.Finished += h);
        var text = new ConcurrentQueue<string>();
        hints.Delta += (_, delta) => text.Enqueue(delta);

        Add(store, "Какой у вас опыт работы с Kubernetes?", 0);
        Assert.Equal(HintRequestOutcome.Queued, hints.RequestManual());
        await finished.Task.WaitAsync(Wait);

        Assert.Equal("начало конец", string.Concat(text));
        Assert.Equal(HintRequestOutcome.AlreadyAnswered, hints.RequestManual());
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task Force_requests_new_answer_for_same_question()
    {
        var (store, provider, hints) = Create();
        await using var _ = hints;
        var count = 0;
        var twice = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hints.Finished += _ =>
        {
            if (Interlocked.Increment(ref count) == 2)
            {
                twice.TrySetResult();
            }
        };

        Add(store, "Какой у вас опыт?", 0);
        hints.RequestManual();
        await WaitUntil(() => count == 1);
        Assert.Equal(HintRequestOutcome.Queued, hints.RequestManual(force: true));
        await twice.Task.WaitAsync(Wait);

        Assert.Equal(2, provider.Requests.Count);
    }

    [Fact]
    public async Task Burst_of_questions_never_builds_a_queue()
    {
        var (store, provider, hints) = Create();
        await using var _ = hints;
        var started = new SemaphoreSlim(0);
        provider.Gate = async (_, ct) =>
        {
            started.Release();
            await Task.Delay(Timeout.Infinite, ct);
        };

        var cancelled = 0;
        hints.Cancelled += _ => Interlocked.Increment(ref cancelled);

        Add(store, "Первый вопрос про архитектуру системы?", 0);
        hints.RequestManual();
        Assert.True(await started.WaitAsync(Wait));

        // Пока первый запрос идёт, приходит ещё 50 вопросов.
        for (var i = 1; i <= 50; i++)
        {
            Add(store, $"Вопрос номер {i} совсем про другое {i * 13}?", i * 30);
            hints.RequestManual();
        }

        Assert.True(await started.WaitAsync(Wait));
        await Task.Delay(300);

        Assert.True(provider.Requests.Count <= 3, $"Запросов к модели: {provider.Requests.Count}");
        Assert.Contains("номер 50", provider.Requests.Last().UserPrompt);

        hints.CancelCurrent();
        await WaitUntil(() => !hints.IsGenerating);
    }

    [Fact]
    public async Task Cancel_stops_generation_and_allows_retry()
    {
        var (store, provider, hints) = Create();
        await using var _ = hints;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Gate = async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        var cancelled = Signal<long>(h => hints.Cancelled += h);
        Add(store, "Сколько это будет стоить?", 0);
        hints.RequestManual();
        await started.Task.WaitAsync(Wait);
        hints.CancelCurrent();
        await cancelled.Task.WaitAsync(Wait);

        provider.Gate = null;
        var finished = Signal<HintFinished>(h => hints.Finished += h);
        Assert.Equal(HintRequestOutcome.Queued, hints.RequestManual());
        await finished.Task.WaitAsync(Wait);
    }

    [Fact]
    public async Task Clear_context_cancels_generation_and_forgets_turns()
    {
        var (store, provider, hints) = Create();
        await using var _ = hints;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.Gate = async (_, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };

        var cancelled = Signal<long>(h => hints.Cancelled += h);
        Add(store, "Какие у вас планы?", 0);
        hints.RequestManual();
        await started.Task.WaitAsync(Wait);

        store.Clear();

        await cancelled.Task.WaitAsync(Wait);
        Assert.Empty(store.Snapshot());
        Assert.Equal(HintRequestOutcome.NoQuestion, hints.RequestManual());
    }

    [Fact]
    public async Task Auto_mode_waits_for_end_of_multi_part_question()
    {
        var speaking = true;
        var (store, provider, hints) = Create(() => Volatile.Read(ref speaking));
        await using var _ = hints;
        hints.AutoEnabled = true;
        var finished = Signal<HintFinished>(h => hints.Finished += h);

        hints.NotifyEntry(Add(store, "Смотрите, у нас есть большой сервис.", 0));
        await Task.Delay(250);
        hints.NotifyEntry(Add(store, "Как бы вы его ускорили?", 2));
        await Task.Delay(300);
        Assert.Empty(provider.Requests);

        Volatile.Write(ref speaking, false);
        await finished.Task.WaitAsync(Wait);

        var request = Assert.Single(provider.Requests);
        Assert.Contains("большой сервис", request.UserPrompt);
        Assert.Contains("ускорили", request.UserPrompt);
    }

    [Fact]
    public async Task Auto_mode_ignores_statements_and_my_speech()
    {
        var (store, provider, hints) = Create();
        await using var _ = hints;
        hints.AutoEnabled = true;

        hints.NotifyEntry(Add(store, "Мы закончили релиз на прошлой неделе.", 0));
        hints.NotifyEntry(Add(store, "А вы как думаете об этом?", 30, Speaker.Me));
        await Task.Delay(400);

        Assert.Empty(provider.Requests);
    }

    [Fact]
    public async Task Invalid_key_stops_auto_requests_until_settings_change()
    {
        var (store, provider, hints) = Create();
        await using var _ = hints;
        hints.AutoEnabled = true;
        provider.Failure = new LlmException(LlmErrorKind.InvalidKey, "неверный ключ");
        var failed = Signal<HintFailed>(h => hints.Failed += h);
        var skipped = Signal<HintRequestOutcome>(h => hints.AutoSkipped += h);

        hints.NotifyEntry(Add(store, "Какой у вас бюджет на проект?", 0));
        Assert.Equal(LlmErrorKind.InvalidKey, (await failed.Task.WaitAsync(Wait)).Kind);

        hints.NotifyEntry(Add(store, "А какие сроки у этого проекта?", 30));
        Assert.Equal(HintRequestOutcome.AutoBlocked, await skipped.Task.WaitAsync(Wait));
        Assert.Single(provider.Requests);

        provider.Failure = null;
        hints.ResetProviderBlocks();
        var finished = Signal<HintFinished>(h => hints.Finished += h);
        hints.NotifyEntry(Add(store, "И кто будет отвечать за результат?", 60));
        await finished.Task.WaitAsync(Wait);
    }

    [Fact]
    public async Task Rate_limit_pauses_auto_requests()
    {
        var (store, provider, hints) = Create();
        await using var _ = hints;
        hints.AutoEnabled = true;
        provider.Failure = new LlmException(LlmErrorKind.RateLimited, "лимит", TimeSpan.FromMinutes(1));
        var failed = Signal<HintFailed>(h => hints.Failed += h);
        var skipped = Signal<HintRequestOutcome>(h => hints.AutoSkipped += h);

        hints.NotifyEntry(Add(store, "Какой у вас бюджет на проект?", 0));
        await failed.Task.WaitAsync(Wait);
        hints.NotifyEntry(Add(store, "А какие сроки у этого проекта?", 30));

        Assert.Equal(HintRequestOutcome.AutoBlocked, await skipped.Task.WaitAsync(Wait));
        Assert.Single(provider.Requests);
    }

    private static (ConversationStore, ScriptedProvider, HintOrchestrator) Create(Func<bool>? speaking = null)
    {
        var store = new ConversationStore();
        var provider = new ScriptedProvider();
        var hints = new HintOrchestrator(
            store,
            () => new HintRuntime(provider, new LlmConnection(null), "m", 100, TimeSpan.FromSeconds(5), new MeetingContext(null, null)),
            speaking ?? (() => false),
            new HintOptions { AutoSettleDelay = TimeSpan.FromMilliseconds(120) });
        return (store, provider, hints);
    }

    private static TranscriptEntry Add(ConversationStore store, string text, double offset, Speaker speaker = Speaker.Remote)
    {
        Assert.Equal(AddResult.Added, store.TryAdd(speaker, text, T0.AddSeconds(offset), T0.AddSeconds(offset + 1), "ru", out var entry));
        return entry!;
    }

    private static TaskCompletionSource<T> Signal<T>(Action<Action<T>> subscribe)
    {
        var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe(value => source.TrySetResult(value));
        return source;
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Условие не выполнилось вовремя");
            await Task.Delay(10);
        }
    }
}

public class SpeechPipelineTests
{
    private sealed class FakeTranscriber : ITranscriber
    {
        private int _finals;

        public int FinalCalls => Volatile.Read(ref _finals);

        public int Delay { get; set; }

        public Func<int, string> Text { get; set; } = n => $"Реплика под номером {n} про совсем разные вещи {n * 17}";

        public string BackendName => "fake";

        public async Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken)
        {
            if (Delay > 0)
            {
                await Task.Delay(Delay, cancellationToken);
            }

            var number = request.IsInterim ? FinalCalls + 1 : Interlocked.Increment(ref _finals);
            return new TranscriptionResult(Text(number), "ru");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Each_utterance_is_transcribed_once_in_order()
    {
        var transcriber = new FakeTranscriber();
        var store = new ConversationStore();
        await using var pipeline = new SpeechPipeline(transcriber, store, new SegmenterOptions { EndSilenceMs = 300 }, () => null);

        for (var i = 0; i < 3; i++)
        {
            Feed(pipeline, AudioSourceKind.System, Voice(0.8));
            Feed(pipeline, AudioSourceKind.System, new float[8000]);
        }

        await pipeline.FlushAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, transcriber.FinalCalls);
        Assert.Equal(3, store.Snapshot().Count);
        Assert.Contains("номером 1", store.Snapshot()[0].Text);
        Assert.All(store.Snapshot(), e => Assert.Equal(Speaker.Remote, e.Speaker));
    }

    [Fact]
    public async Task Microphone_is_labelled_as_user()
    {
        var store = new ConversationStore();
        await using var pipeline = new SpeechPipeline(new FakeTranscriber(), store, new SegmenterOptions { EndSilenceMs = 300 }, () => null);

        Feed(pipeline, AudioSourceKind.Microphone, Voice(0.8));
        Feed(pipeline, AudioSourceKind.Microphone, new float[8000]);
        await pipeline.FlushAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(Speaker.Me, Assert.Single(store.Snapshot()).Speaker);
    }

    [Fact]
    public async Task Paused_pipeline_ignores_audio()
    {
        var transcriber = new FakeTranscriber();
        var store = new ConversationStore();
        await using var pipeline = new SpeechPipeline(transcriber, store, new SegmenterOptions { EndSilenceMs = 300 }, () => null);

        await pipeline.SetPausedAsync(true);
        Feed(pipeline, AudioSourceKind.System, Voice(1));
        Feed(pipeline, AudioSourceKind.System, new float[8000]);
        await pipeline.FlushAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, transcriber.FinalCalls);
        Assert.Empty(store.Snapshot());
    }

    [Fact]
    public async Task Flush_returns_text_of_unfinished_utterance()
    {
        var store = new ConversationStore();
        await using var pipeline = new SpeechPipeline(new FakeTranscriber(), store, new SegmenterOptions(), () => null);

        Feed(pipeline, AudioSourceKind.System, Voice(1));
        await pipeline.FlushAsync(TimeSpan.FromSeconds(5));

        Assert.Single(store.Snapshot());
    }

    [Fact]
    public async Task Audio_callback_is_not_blocked_by_slow_recognition()
    {
        var transcriber = new FakeTranscriber { Delay = 400 };
        var store = new ConversationStore();
        await using var pipeline = new SpeechPipeline(transcriber, store, new SegmenterOptions { EndSilenceMs = 200 }, () => null);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
        {
            Feed(pipeline, AudioSourceKind.System, Voice(0.5));
            Feed(pipeline, AudioSourceKind.System, new float[5000]);
        }

        watch.Stop();
        Assert.True(watch.ElapsedMilliseconds < 300, $"Push занял {watch.ElapsedMilliseconds} мс");
    }

    private static void Feed(SpeechPipeline pipeline, AudioSourceKind source, float[] samples)
    {
        for (var i = 0; i < samples.Length; i += 1600)
        {
            pipeline.Push(source, samples.AsMemory(i, Math.Min(1600, samples.Length - i)));
        }
    }

    private static float[] Voice(double seconds) => ResamplerTests.Sine(220, SpeechAudio.SampleRate, seconds, 0.25);
}
