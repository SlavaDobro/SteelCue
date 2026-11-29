using System.Collections.Concurrent;
using SteelCue.Core.Audio;
using SteelCue.Core.Conversation;
using SteelCue.Core.Hints;
using SteelCue.Core.Llm;
using SteelCue.Core.Speech;
using SteelCue.Providers.Realtime;
using SteelCue.TestServer;

namespace SteelCue.Tests;

public class RealtimeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task Session_is_configured_for_text_answers_on_demand()
    {
        await using var server = new FakeRealtimeServer();
        await using var client = await OpenAiRealtimeClient.ConnectAsync(Options(server, language: "ru"), CancellationToken.None);

        var update = Assert.Single(server.OfType("session.update"));
        var session = update["session"]!;
        Assert.Equal("realtime", (string?)session["type"]);
        Assert.Equal("text", (string?)session["output_modalities"]![0]);
        Assert.Contains("Помогай пользователю", (string?)session["instructions"]);

        var input = session["audio"]!["input"]!;
        Assert.Equal("audio/pcm", (string?)input["format"]!["type"]);
        Assert.Equal(24000, (int)input["format"]!["rate"]!);
        Assert.Equal("gpt-4o-mini-transcribe", (string?)input["transcription"]!["model"]);
        Assert.Equal("ru", (string?)input["transcription"]!["language"]);
        Assert.Equal("server_vad", (string?)input["turn_detection"]!["type"]);
        Assert.False((bool)input["turn_detection"]!["create_response"]!);
        Assert.False((bool)input["turn_detection"]!["interrupt_response"]!);

        Assert.Equal("Bearer test-key", Assert.Single(server.AuthorizationHeaders));
        Assert.Equal("/v1/realtime?model=gpt-realtime-2.1", Assert.Single(server.RequestPaths));
    }

    [Fact]
    public async Task Invalid_key_is_reported()
    {
        await using var server = new FakeRealtimeServer();
        var error = await Assert.ThrowsAsync<LlmException>(() =>
            OpenAiRealtimeClient.ConnectAsync(Options(server) with { ApiKey = "bad-key" }, CancellationToken.None));
        Assert.Equal(LlmErrorKind.InvalidKey, error.Kind);
    }

    [Theory]
    [InlineData("wss://api.openai.com/v1/realtime", null, LlmErrorKind.NotConfigured)]
    [InlineData("ws://example.com/v1/realtime", "k", LlmErrorKind.NotConfigured)]
    [InlineData("ws://127.0.0.1:1/v1/realtime", "k", LlmErrorKind.Network)]
    public async Task Connection_rules(string url, string? key, LlmErrorKind expected)
    {
        var options = new RealtimeOptions(new Uri(url), key, "gpt-realtime-2.1", "i", "gpt-4o-mini-transcribe", null, 600);
        var error = await Assert.ThrowsAsync<LlmException>(() => OpenAiRealtimeClient.ConnectAsync(options, CancellationToken.None));
        Assert.Equal(expected, error.Kind);
    }

    [Fact]
    public async Task System_audio_becomes_transcript_entry()
    {
        await using var server = new FakeRealtimeServer();
        var store = new ConversationStore();
        var hub = new RealtimeHub();
        await using var pipeline = await StartPipeline(server, store, hub);

        var entry = Signal<TranscriptEntry>(h => pipeline.EntryAdded += h);
        var interim = new ConcurrentQueue<InterimTranscript>();
        pipeline.InterimReceived += interim.Enqueue;
        var recognizing = new ConcurrentQueue<bool>();
        pipeline.RecognizingChanged += recognizing.Enqueue;

        Feed(pipeline, AudioSourceKind.System, Voice(1.2));
        Feed(pipeline, AudioSourceKind.System, new float[16000]);

        var added = await entry.Task.WaitAsync(Wait);
        Assert.Equal(Speaker.Remote, added.Speaker);
        Assert.Equal(server.Transcript, added.Text);
        Assert.Contains(interim, i => i.Text.Length > 0);
        Assert.Equal([true, false], recognizing.ToArray());
        Assert.False(pipeline.IsRemoteSpeaking);

        // 2,2 с звука в PCM16 24 кГц: около 105 КБ, отправка кусками по 100 мс.
        Assert.InRange(server.AudioBytes, 95_000, 110_000);
        Assert.Same(hub.Current, hub.Current);
        Assert.NotNull(hub.Current);
    }

    [Fact]
    public async Task Microphone_is_not_sent_in_realtime_mode()
    {
        await using var server = new FakeRealtimeServer();
        await using var pipeline = await StartPipeline(server, new ConversationStore(), new RealtimeHub());

        Feed(pipeline, AudioSourceKind.Microphone, Voice(1));
        await Task.Delay(300);

        Assert.Equal(0, server.AudioBytes);
    }

    [Fact]
    public async Task Paused_pipeline_sends_no_audio()
    {
        await using var server = new FakeRealtimeServer();
        await using var pipeline = await StartPipeline(server, new ConversationStore(), new RealtimeHub());

        await pipeline.SetPausedAsync(true);
        Feed(pipeline, AudioSourceKind.System, Voice(1));
        await Task.Delay(300);

        Assert.Equal(0, server.AudioBytes);
        Assert.Single(server.OfType("input_audio_buffer.clear"));
    }

    [Fact]
    public async Task Question_is_answered_automatically_by_the_same_model()
    {
        await using var server = new FakeRealtimeServer();
        var store = new ConversationStore();
        var hub = new RealtimeHub();
        await using var pipeline = await StartPipeline(server, store, hub);
        await using var hints = CreateHints(store, hub, pipeline, new MeetingContext("Собеседование DevOps", "Резюме: 5 лет Kubernetes", HintProfiles.Find("interview").Instruction));
        hints.AutoEnabled = true;
        pipeline.EntryAdded += hints.NotifyEntry;

        var text = new ConcurrentQueue<string>();
        hints.Delta += (_, delta) => text.Enqueue(delta);
        var finished = Signal<HintFinished>(h => hints.Finished += h);

        Feed(pipeline, AudioSourceKind.System, Voice(1.2));
        Feed(pipeline, AudioSourceKind.System, new float[16000]);
        await finished.Task.WaitAsync(Wait);

        Assert.Equal("Краткий ответ Realtime.", string.Concat(text));
        var request = Assert.Single(server.OfType("response.create"));
        var instructions = (string)request["response"]!["instructions"]!;
        Assert.Equal("text", (string?)request["response"]!["output_modalities"]![0]);
        Assert.StartsWith(PromptBuilder.CoreInstruction, instructions);
        Assert.Contains("собеседование", instructions);
        Assert.Contains("Резюме: 5 лет Kubernetes", instructions);
        Assert.Contains(server.Transcript, instructions);
    }

    [Fact]
    public async Task Cancel_stops_response_on_server_and_next_request_works()
    {
        await using var server = new FakeRealtimeServer { StallResponses = true };
        var store = new ConversationStore();
        var hub = new RealtimeHub();
        await using var pipeline = await StartPipeline(server, store, hub);
        await using var hints = CreateHints(store, hub, pipeline, new MeetingContext(null, null));

        var entry = Signal<TranscriptEntry>(h => pipeline.EntryAdded += h);
        Feed(pipeline, AudioSourceKind.System, Voice(1.2));
        Feed(pipeline, AudioSourceKind.System, new float[16000]);
        await entry.Task.WaitAsync(Wait);

        var started = Signal<HintStarted>(h => hints.Started += h);
        var cancelled = Signal<long>(h => hints.Cancelled += h);
        hints.RequestManual();
        await started.Task.WaitAsync(Wait);
        await Task.Delay(200);
        hints.CancelCurrent();
        await cancelled.Task.WaitAsync(Wait);
        Assert.Single(server.OfType("response.cancel"));

        server.StallResponses = false;
        var finished = Signal<HintFinished>(h => hints.Finished += h);
        var failed = Signal<HintFailed>(h => hints.Failed += h);
        hints.RequestManual(force: true);
        var first = await Task.WhenAny(finished.Task, failed.Task).WaitAsync(Wait);
        Assert.Same(finished.Task, first);
    }

    [Fact]
    public async Task Reconnects_after_network_loss_and_restores_context()
    {
        await using var server = new FakeRealtimeServer();
        var store = new ConversationStore();
        var hub = new RealtimeHub();
        await using var pipeline = await StartPipeline(server, store, hub);

        var entry = Signal<TranscriptEntry>(h => pipeline.EntryAdded += h);
        Feed(pipeline, AudioSourceKind.System, Voice(1.2));
        Feed(pipeline, AudioSourceKind.System, new float[16000]);
        await entry.Task.WaitAsync(Wait);
        var firstClient = hub.Current;

        server.DropAll();

        var deadline = DateTime.UtcNow + Wait;
        while ((server.Connections < 2 || hub.Current is null || hub.Current == firstClient) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Equal(2, server.Connections);
        Assert.NotNull(hub.Current);
        var context = Assert.Single(server.OfType("conversation.item.create"));
        Assert.Contains(server.Transcript, (string)context["item"]!["content"]![0]!["text"]!);

        // После переподключения звук снова уходит на сервер.
        var before = server.AudioBytes;
        Feed(pipeline, AudioSourceKind.System, Voice(0.5));
        deadline = DateTime.UtcNow + Wait;
        while (server.AudioBytes == before && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.True(server.AudioBytes > before);
    }

    [Fact]
    public async Task Answer_requires_running_session()
    {
        var provider = new RealtimeAnswerProvider(new RealtimeHub());
        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(new LlmConnection(null), new LlmRequest("m", "s", null, "u", 100, TimeSpan.FromSeconds(5)), CancellationToken.None))
            {
            }
        });
        Assert.Equal(LlmErrorKind.NotConfigured, error.Kind);
    }

    private static RealtimeOptions Options(FakeRealtimeServer server, string? language = null) => new(
        server.Endpoint,
        "test-key",
        "gpt-realtime-2.1",
        PromptBuilder.SystemPrompt,
        "gpt-4o-mini-transcribe",
        language,
        600);

    private static Task<RealtimeSpeechPipeline> StartPipeline(FakeRealtimeServer server, ConversationStore store, RealtimeHub hub) =>
        RealtimeSpeechPipeline.StartAsync(hub, ct => OpenAiRealtimeClient.ConnectAsync(Options(server), ct), store, CancellationToken.None);

    private static HintOrchestrator CreateHints(ConversationStore store, RealtimeHub hub, RealtimeSpeechPipeline pipeline, MeetingContext meeting)
    {
        var provider = new RealtimeAnswerProvider(hub);
        return new HintOrchestrator(
            store,
            () => new HintRuntime(provider, new LlmConnection(null), "gpt-realtime-2.1", 500, TimeSpan.FromSeconds(5), meeting),
            () => pipeline.IsRemoteSpeaking,
            new HintOptions { AutoSettleDelay = TimeSpan.FromMilliseconds(200), QuestionMarkDelay = TimeSpan.FromMilliseconds(50) });
    }

    private static void Feed(RealtimeSpeechPipeline pipeline, AudioSourceKind source, float[] samples)
    {
        for (var i = 0; i < samples.Length; i += 1600)
        {
            pipeline.Push(source, samples.AsMemory(i, Math.Min(1600, samples.Length - i)));
        }
    }

    private static float[] Voice(double seconds) => ResamplerTests.Sine(220, SpeechAudio.SampleRate, seconds, 0.25);

    private static TaskCompletionSource<T> Signal<T>(Action<Action<T>> subscribe)
    {
        var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        subscribe(value => source.TrySetResult(value));
        return source;
    }
}

public class ProfileTests
{
    [Fact]
    public void Profile_and_custom_wishes_follow_required_instruction()
    {
        var prompt = PromptBuilder.BuildSystemPrompt(new MeetingContext(
            null, null, HintProfiles.Find("sales").Instruction, "Отвечай короче"));

        Assert.StartsWith(PromptBuilder.CoreInstruction, prompt);
        Assert.Contains("Разговор с клиентом", prompt);
        Assert.Contains("Пожелания пользователя к подсказкам: Отвечай короче", prompt);
        Assert.EndsWith("тезисы начинай с символа «•».", prompt);
    }

    [Fact]
    public void Unknown_profile_falls_back_to_general()
    {
        Assert.Equal(HintProfiles.DefaultId, HintProfiles.Find("missing").Id);
        Assert.Equal(PromptBuilder.SystemPrompt, PromptBuilder.BuildSystemPrompt(new MeetingContext(null, null)));
    }

    [Fact]
    public void Every_profile_keeps_no_fabrication_rule()
    {
        foreach (var profile in HintProfiles.All)
        {
            var prompt = PromptBuilder.BuildSystemPrompt(new MeetingContext(null, null, profile.Instruction));
            Assert.Contains("Не выдумывай факты", prompt);
        }
    }
}

public class AnswerStyleTests
{
    [Fact]
    public void Simple_style_asks_for_plain_words_and_keeps_core_rules()
    {
        var prompt = PromptBuilder.BuildSystemPrompt(new MeetingContext(
            null, null, HintProfiles.Find("interview").Instruction, "Добавляй пример", AnswerStyles.Get(AnswerStyle.Simple).Instruction));

        Assert.StartsWith(PromptBuilder.CoreInstruction, prompt);
        Assert.Contains("Стиль ответа: Пиши простыми разговорными словами", prompt);
        Assert.True(prompt.IndexOf("Тип разговора", StringComparison.Ordinal) < prompt.IndexOf("Стиль ответа", StringComparison.Ordinal));
        Assert.True(prompt.IndexOf("Стиль ответа", StringComparison.Ordinal) < prompt.IndexOf("Пожелания пользователя", StringComparison.Ordinal));
        Assert.Contains("Не выдумывай факты", prompt);
    }

    [Fact]
    public void Standard_style_adds_nothing()
    {
        Assert.Null(AnswerStyles.Get(AnswerStyle.Standard).Instruction);
        Assert.Equal(PromptBuilder.SystemPrompt, PromptBuilder.BuildSystemPrompt(new MeetingContext(null, null)));
    }

    [Fact]
    public void Styles_cycle_through_all_values()
    {
        var seen = new List<AnswerStyle>();
        var style = AnswerStyle.Standard;
        for (var i = 0; i < AnswerStyles.All.Count; i++)
        {
            seen.Add(style);
            style = AnswerStyles.Next(style);
        }

        Assert.Equal(AnswerStyle.Standard, style);
        Assert.Equal(AnswerStyles.All.Count, seen.Distinct().Count());
    }

    [Fact]
    public async Task Style_reaches_the_model_request()
    {
        var store = new ConversationStore();
        var provider = new ScriptedProvider();
        await using var hints = new HintOrchestrator(
            store,
            () => new HintRuntime(provider, new LlmConnection(null), "m", 100, TimeSpan.FromSeconds(5),
                new MeetingContext(null, null, StyleInstruction: AnswerStyles.Get(AnswerStyle.Simple).Instruction)),
            () => false);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hints.Finished += _ => finished.TrySetResult();

        store.TryAdd(Speaker.Remote, "Что такое замыкание в JavaScript?", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "ru", out _);
        hints.RequestManual();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains("простыми разговорными словами", Assert.Single(provider.Requests).SystemPrompt);
    }
}
