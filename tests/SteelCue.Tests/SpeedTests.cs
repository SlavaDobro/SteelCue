using System.Diagnostics;
using System.Text.Json;
using SteelCue.Core.Conversation;
using SteelCue.Core.Hints;
using SteelCue.Core.Llm;
using SteelCue.Providers;
using SteelCue.TestServer;

namespace SteelCue.Tests;

public class SpeedTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow;

    [Fact]
    public async Task Question_mark_triggers_auto_answer_without_full_settle_delay()
    {
        var store = new ConversationStore();
        var provider = new ScriptedProvider();
        await using var hints = new HintOrchestrator(
            store,
            () => new HintRuntime(provider, new LlmConnection(null), "m", 100, TimeSpan.FromSeconds(5), new MeetingContext(null, null)),
            () => false,
            new HintOptions { AutoSettleDelay = TimeSpan.FromSeconds(3), QuestionMarkDelay = TimeSpan.FromMilliseconds(100) });
        hints.AutoEnabled = true;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hints.Started += _ => started.TrySetResult();

        store.TryAdd(Speaker.Remote, "Сколько лет вы работаете с базами данных?", T0, T0.AddSeconds(2), "ru", out var entry);
        var watch = Stopwatch.StartNew();
        hints.NotifyEntry(entry!);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(watch.ElapsedMilliseconds < 1500, $"Ждали {watch.ElapsedMilliseconds} мс");
    }

    [Fact]
    public async Task Statement_without_question_mark_waits_for_settle_delay()
    {
        var store = new ConversationStore();
        var provider = new ScriptedProvider();
        await using var hints = new HintOrchestrator(
            store,
            () => new HintRuntime(provider, new LlmConnection(null), "m", 100, TimeSpan.FromSeconds(5), new MeetingContext(null, null)),
            () => false,
            new HintOptions { AutoSettleDelay = TimeSpan.FromMilliseconds(700), QuestionMarkDelay = TimeSpan.FromMilliseconds(50) });
        hints.AutoEnabled = true;

        store.TryAdd(Speaker.Remote, "Расскажите про ваш последний проект", T0, T0.AddSeconds(2), "ru", out var entry);
        hints.NotifyEntry(entry!);
        await Task.Delay(300);
        Assert.Empty(provider.Requests);

        await Task.Delay(1000);
        Assert.Single(provider.Requests);
    }

    [Fact]
    public async Task Claude_fast_mode_sends_speed_fast()
    {
        await using var server = new FakeLlmServer();
        var provider = new AnthropicProvider();

        await Drain(provider, new LlmConnection("test-secret", server.BaseUri), Request("claude-opus-5-5", fast: true));

        using var body = JsonDocument.Parse(Assert.Single(server.Requests).Body);
        Assert.Equal("fast", body.RootElement.GetProperty("speed").GetString());
    }

    [Fact]
    public async Task Claude_fast_mode_is_skipped_for_unsupported_model()
    {
        await using var server = new FakeLlmServer();
        var provider = new AnthropicProvider();

        await Drain(provider, new LlmConnection("test-secret", server.BaseUri), Request("claude-haiku-4-5", fast: true));

        using var body = JsonDocument.Parse(Assert.Single(server.Requests).Body);
        Assert.False(body.RootElement.TryGetProperty("speed", out _));
    }

    [Fact]
    public async Task Claude_fast_mode_falls_back_to_standard_speed_on_rate_limit()
    {
        await using var server = new FakeLlmServer
        {
            Handler = request => request.Body.Contains("\"speed\"", StringComparison.Ordinal)
                ? new FakeResponse.Status(429)
                : new FakeResponse.Stream(["обычная ", "скорость"]),
        };
        var provider = new AnthropicProvider();

        var text = await Drain(provider, new LlmConnection("test-secret", server.BaseUri), Request("claude-opus-5-5", fast: true));

        Assert.Equal("обычная скорость", text);
        Assert.Equal(2, server.GenerationCount);
    }

    [Theory]
    [InlineData("anthropic")]
    [InlineData("custom")]
    public async Task Warm_up_opens_connection_without_key_or_data(string kind)
    {
        await using var server = new FakeLlmServer();
        ILlmProvider provider = kind == "anthropic" ? new AnthropicProvider() : OpenAiCompatibleProvider.CreateCustom();
        var endpoint = kind == "anthropic" ? server.BaseUri : server.OpenAiUri;

        await provider.WarmUpAsync(new LlmConnection("test-secret", endpoint), CancellationToken.None);

        var request = Assert.Single(server.Requests);
        Assert.Equal("HEAD", request.Method);
        Assert.Equal("/", request.Path);
        Assert.Empty(request.Body);
        Assert.DoesNotContain(request.Headers.Values, value => value.Contains("test-secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Warm_up_never_throws_when_server_is_down()
    {
        var provider = OpenAiCompatibleProvider.CreateCustom();
        await provider.WarmUpAsync(new LlmConnection(null, new Uri("http://127.0.0.1:1/v1")), CancellationToken.None);
    }

    private static LlmRequest Request(string model, bool fast) =>
        new(model, "s", null, "u", 300, TimeSpan.FromSeconds(8), fast);

    private static async Task<string> Drain(ILlmProvider provider, LlmConnection connection, LlmRequest request)
    {
        var text = string.Empty;
        await foreach (var item in provider.StreamAsync(connection, request, CancellationToken.None))
        {
            text += item.Text;
        }

        return text;
    }
}
