using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SteelCue.App.Interop;
using SteelCue.Core.Llm;
using SteelCue.Providers;
using SteelCue.TestServer;

namespace SteelCue.Tests;

/// <summary>Настоящие SDK OpenAI и Anthropic против локального сервера с их протоколами.</summary>
public class ProviderTests
{
    public static TheoryData<string> Kinds => new() { "custom", "anthropic" };

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Streams_text_in_order(string kind)
    {
        await using var server = new FakeLlmServer();
        var (provider, connection) = Create(kind, server);

        var result = await Collect(provider, connection, Request(kind));

        Assert.Equal("Короткий ответ от сервера.", result.Text);
        Assert.Equal(LlmFinishReason.Completed, result.Finish);
        Assert.True(result.Deltas >= 4);
        Assert.Equal(1, server.GenerationCount);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Reports_truncated_answer(string kind)
    {
        await using var server = new FakeLlmServer { Handler = _ => new FakeResponse.Stream(["обрезано"], Finish: "length") };
        var (provider, connection) = Create(kind, server);

        var result = await Collect(provider, connection, Request(kind));

        Assert.Equal(LlmFinishReason.Truncated, result.Finish);
    }

    [Theory]
    [InlineData("custom", 401, LlmErrorKind.InvalidKey)]
    [InlineData("anthropic", 401, LlmErrorKind.InvalidKey)]
    [InlineData("custom", 403, LlmErrorKind.Forbidden)]
    [InlineData("anthropic", 403, LlmErrorKind.Forbidden)]
    [InlineData("custom", 404, LlmErrorKind.ModelNotFound)]
    [InlineData("anthropic", 404, LlmErrorKind.ModelNotFound)]
    [InlineData("custom", 400, LlmErrorKind.BadRequest)]
    [InlineData("anthropic", 400, LlmErrorKind.BadRequest)]
    [InlineData("custom", 429, LlmErrorKind.RateLimited)]
    [InlineData("anthropic", 429, LlmErrorKind.RateLimited)]
    [InlineData("custom", 500, LlmErrorKind.ServerError)]
    [InlineData("anthropic", 500, LlmErrorKind.ServerError)]
    public async Task Maps_http_errors(string kind, int status, LlmErrorKind expected)
    {
        await using var server = new FakeLlmServer { Handler = _ => new FakeResponse.Status(status) };
        var (provider, connection) = Create(kind, server);

        var error = await Assert.ThrowsAsync<LlmException>(() => Collect(provider, connection, Request(kind)));

        Assert.Equal(expected, error.Kind);
        Assert.DoesNotContain("test failure", error.Message);
        Assert.DoesNotContain("test-secret", error.Message);
    }

    [Fact]
    public async Task Openai_reads_retry_after()
    {
        await using var server = new FakeLlmServer { Handler = _ => new FakeResponse.Status(429, "1") };
        var (provider, connection) = Create("custom", server);

        var error = await Assert.ThrowsAsync<LlmException>(() => Collect(provider, connection, Request("custom")));

        Assert.Equal(LlmErrorKind.RateLimited, error.Kind);
        Assert.Equal(TimeSpan.FromSeconds(1), error.RetryAfter);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Detects_stalled_stream(string kind)
    {
        await using var server = new FakeLlmServer { Handler = _ => new FakeResponse.Stall(["начало"]) };
        var (provider, connection) = Create(kind, server);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<LlmException>(() =>
            Collect(provider, connection, Request(kind, idle: TimeSpan.FromMilliseconds(700))));

        Assert.Equal(LlmErrorKind.Timeout, error.Kind);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Прошло {watch.Elapsed}");
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Detects_dropped_connection(string kind)
    {
        await using var server = new FakeLlmServer { Handler = _ => new FakeResponse.Drop(["начало"]) };
        var (provider, connection) = Create(kind, server);

        var error = await Assert.ThrowsAsync<LlmException>(() => Collect(provider, connection, Request(kind)));

        Assert.Contains(error.Kind, new[] { LlmErrorKind.Network, LlmErrorKind.Unknown });
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Reports_unreachable_server(string kind)
    {
        var port = FreePort();
        var endpoint = new Uri(kind == "custom" ? $"http://127.0.0.1:{port}/v1" : $"http://127.0.0.1:{port}");
        var provider = ProviderFor(kind);

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            Collect(provider, new LlmConnection("test-secret", endpoint), Request(kind)));

        Assert.Equal(LlmErrorKind.Network, error.Kind);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Cancellation_stops_stream(string kind)
    {
        await using var server = new FakeLlmServer { Handler = _ => new FakeResponse.Stall(["начало"]) };
        var (provider, connection) = Create(kind, server);
        using var cts = new CancellationTokenSource();

        var ex = await Record.ExceptionAsync(async () =>
        {
            await foreach (var item in provider.StreamAsync(connection, Request(kind), cts.Token))
            {
                if (item.Text is not null)
                {
                    await cts.CancelAsync();
                }
            }
        });

        Assert.IsAssignableFrom<OperationCanceledException>(ex);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Lists_models(string kind)
    {
        await using var server = new FakeLlmServer();
        var (provider, connection) = Create(kind, server);

        var models = await provider.ListModelsAsync(connection, CancellationToken.None);

        Assert.Equal(new[] { "test-model-a", "test-model-b" }, models.Select(m => m.Id));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Model_list_reports_invalid_key(string kind)
    {
        await using var server = new FakeLlmServer();
        var (provider, _) = Create(kind, server);
        var connection = new LlmConnection("bad-key", kind == "custom" ? server.OpenAiUri : server.BaseUri);

        var error = await Assert.ThrowsAsync<LlmException>(() => provider.ListModelsAsync(connection, CancellationToken.None));

        Assert.Equal(LlmErrorKind.InvalidKey, error.Kind);
    }

    [Fact]
    public async Task Anthropic_refusal_is_reported()
    {
        await using var server = new FakeLlmServer { Handler = _ => new FakeResponse.Stream(["часть"], Finish: "refusal") };
        var (provider, connection) = Create("anthropic", server);

        var error = await Assert.ThrowsAsync<LlmException>(() => Collect(provider, connection, Request("anthropic")));

        Assert.Equal(LlmErrorKind.Refused, error.Kind);
    }

    [Fact]
    public async Task Anthropic_request_has_expected_shape()
    {
        await using var server = new FakeLlmServer();
        var (provider, connection) = Create("anthropic", server);

        await Collect(provider, connection, new LlmRequest(
            "claude-opus-5-5", "system text", "stable context", "user text", 2000, TimeSpan.FromSeconds(5)));

        var recorded = Assert.Single(server.Requests);
        Assert.Equal("Bearer test-secret", recorded.Headers["Authorization"]);
        Assert.Contains("server-side-fallback-2026-07-01", recorded.Headers["anthropic-beta"]);

        using var body = JsonDocument.Parse(recorded.Body);
        var root = body.RootElement;
        Assert.Equal("claude-opus-5-5", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal("default", root.GetProperty("fallbacks").GetString());
        Assert.Equal("low", root.GetProperty("output_config").GetProperty("effort").GetString());
        Assert.False(root.TryGetProperty("thinking", out _));

        var content = root.GetProperty("messages")[0].GetProperty("content");
        Assert.Equal("stable context", content[0].GetProperty("text").GetString());
        Assert.Equal("ephemeral", content[0].GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("user text", content[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task Older_claude_model_gets_no_new_only_parameters()
    {
        await using var server = new FakeLlmServer();
        var (provider, connection) = Create("anthropic", server);

        await Collect(provider, connection, new LlmRequest(
            "claude-haiku-4-5", "s", null, "u", 500, TimeSpan.FromSeconds(5)));

        using var body = JsonDocument.Parse(Assert.Single(server.Requests).Body);
        Assert.False(body.RootElement.TryGetProperty("fallbacks", out _));
        Assert.False(body.RootElement.TryGetProperty("output_config", out _));
    }

    [Fact]
    public async Task Custom_endpoint_request_has_expected_shape()
    {
        await using var server = new FakeLlmServer();
        var (provider, connection) = Create("custom", server);

        await Collect(provider, connection, new LlmRequest("local", "system text", "stable", "user text", 700, TimeSpan.FromSeconds(5)));

        var recorded = Assert.Single(server.Requests);
        Assert.Equal("/v1/chat/completions", recorded.Path);
        Assert.Equal("Bearer test-secret", recorded.Headers["Authorization"]);

        using var body = JsonDocument.Parse(recorded.Body);
        var root = body.RootElement;
        Assert.Equal(700, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("system", root.GetProperty("messages")[0].GetProperty("role").GetString());
        Assert.Contains("stable", root.GetProperty("messages")[1].GetProperty("content").GetString());
    }

    [Theory]
    [InlineData("http://203.0.113.5/v1")]
    [InlineData("http://example.com/v1")]
    [InlineData("ftp://localhost/v1")]
    public async Task Custom_endpoint_rejects_plain_http_to_internet(string url)
    {
        var provider = OpenAiCompatibleProvider.CreateCustom();

        var error = await Assert.ThrowsAsync<LlmException>(() =>
            Collect(provider, new LlmConnection("test-secret", new Uri(url)), Request("custom")));

        Assert.Equal(LlmErrorKind.NotConfigured, error.Kind);
    }

    [Theory]
    [InlineData("https://api.example.com/v1", true)]
    [InlineData("http://localhost:11434/v1", true)]
    [InlineData("http://127.0.0.1:1234/v1", true)]
    [InlineData("http://192.168.1.20:8000/v1", true)]
    [InlineData("http://10.0.0.5:8000/v1", true)]
    [InlineData("http://172.32.0.1/v1", false)]
    [InlineData("http://8.8.8.8/v1", false)]
    public void Endpoint_safety_rules(string url, bool expected)
    {
        Assert.Equal(expected, ProviderSupport.IsSafeEndpoint(new Uri(url)));
    }

    [Fact]
    public void Anthropic_ignores_base_url_from_environment()
    {
        // Переменная ANTHROPIC_BASE_URL не должна перенаправлять ключ и текст разговора.
        Assert.Equal("https://api.anthropic.com", AnthropicProvider.ResolveBaseUrl(new LlmConnection("k")));
        Assert.Equal("http://127.0.0.1:9", AnthropicProvider.ResolveBaseUrl(new LlmConnection("k", new Uri("http://127.0.0.1:9/"))));
    }

    [Fact]
    public async Task Missing_key_is_reported_before_network()
    {
        var error = await Assert.ThrowsAsync<LlmException>(() =>
            Collect(new AnthropicProvider(), new LlmConnection(null), Request("anthropic")));
        Assert.Equal(LlmErrorKind.NotConfigured, error.Kind);

        error = await Assert.ThrowsAsync<LlmException>(() =>
            Collect(OpenAiCompatibleProvider.CreateOpenAi(), new LlmConnection(" "), Request("openai")));
        Assert.Equal(LlmErrorKind.NotConfigured, error.Kind);
    }

    [Fact]
    public void Connection_never_prints_key() =>
        Assert.DoesNotContain("test-secret", new LlmConnection("test-secret", new Uri("https://x.example/v1")).ToString());

    private static ILlmProvider ProviderFor(string kind) =>
        kind == "custom" ? OpenAiCompatibleProvider.CreateCustom() : new AnthropicProvider();

    private static (ILlmProvider, LlmConnection) Create(string kind, FakeLlmServer server) => kind == "custom"
        ? (OpenAiCompatibleProvider.CreateCustom(), new LlmConnection("test-secret", server.OpenAiUri))
        : (new AnthropicProvider(), new LlmConnection("test-secret", server.BaseUri));

    private static LlmRequest Request(string kind, TimeSpan? idle = null) => new(
        kind == "anthropic" ? "claude-haiku-4-5" : "test-model",
        "Системная инструкция",
        "Тема встречи",
        "Вопрос пользователя",
        256,
        idle ?? TimeSpan.FromSeconds(8));

    private static async Task<(string Text, int Deltas, LlmFinishReason? Finish)> Collect(
        ILlmProvider provider, LlmConnection connection, LlmRequest request)
    {
        var text = new StringBuilder();
        var deltas = 0;
        LlmFinishReason? finish = null;
        await foreach (var item in provider.StreamAsync(connection, request, CancellationToken.None))
        {
            if (item.Text is not null)
            {
                text.Append(item.Text);
                deltas++;
            }

            finish = item.Finish ?? finish;
        }

        return (text.ToString(), deltas, finish);
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

public class CredentialStoreTests
{
    [Fact]
    public void Round_trips_and_deletes_in_windows_credential_manager()
    {
        var store = new CredentialStore();
        var name = $"unit-test/{Guid.NewGuid():N}";
        const string secret = "тестовый-ключ-sk-1234567890";

        try
        {
            Assert.Null(store.Get(name));
            store.Set(name, secret);
            Assert.Equal(secret, store.Get(name));
            store.Set(name, "второе значение");
            Assert.Equal("второе значение", store.Get(name));
        }
        finally
        {
            store.Delete(name);
        }

        Assert.Null(store.Get(name));
        store.Delete(name);
    }
}
