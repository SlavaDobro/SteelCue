using System.Text;
using System.Text.Json;
using SteelCue.Core.Llm;
using SteelCue.Providers;
using SteelCue.TestServer;

namespace SteelCue.Tests;

public class ReasoningTests
{
    [Theory]
    [InlineData(ReasoningLevel.Low, "low")]
    [InlineData(ReasoningLevel.Medium, "medium")]
    [InlineData(ReasoningLevel.High, "high")]
    [InlineData(ReasoningLevel.Minimal, "none")]
    public async Task Sends_reasoning_effort(ReasoningLevel level, string expected)
    {
        await using var server = new FakeLlmServer();
        var provider = OpenAiCompatibleProvider.CreateCustom();

        await Drain(provider, server, level);

        Assert.Equal(expected, Effort(Assert.Single(server.Requests).Body));
    }

    [Fact]
    public async Task Auto_level_sends_nothing()
    {
        await using var server = new FakeLlmServer();
        await Drain(OpenAiCompatibleProvider.CreateCustom(), server, ReasoningLevel.Auto);
        Assert.Null(Effort(Assert.Single(server.Requests).Body));
    }

    [Fact]
    public async Task Unsupported_level_falls_back_and_is_remembered()
    {
        // Модель не знает уровня «none» (как gpt-6.2-sol): ожидаем откат на «minimal».
        await using var server = new FakeLlmServer
        {
            Handler = request => Effort(request.Body) == "none"
                ? new FakeResponse.Status(400)
                : new FakeResponse.Stream(["ответ"]),
        };
        var provider = OpenAiCompatibleProvider.CreateCustom();

        Assert.Equal("ответ", await Drain(provider, server, ReasoningLevel.Minimal));
        Assert.Equal(new string?[] { "none", "minimal" }, server.Requests.Select(r => Effort(r.Body)).ToArray());

        // Второй запрос сразу идёт с рабочим уровнем, без лишней попытки.
        await Drain(provider, server, ReasoningLevel.Minimal);
        Assert.Equal(3, server.GenerationCount);
        Assert.Equal("minimal", Effort(server.Requests.Last().Body));
    }

    [Fact]
    public async Task Model_without_reasoning_gets_request_without_parameter()
    {
        await using var server = new FakeLlmServer
        {
            Handler = request => Effort(request.Body) is not null
                ? new FakeResponse.Status(400)
                : new FakeResponse.Stream(["без рассуждений"]),
        };

        Assert.Equal("без рассуждений", await Drain(OpenAiCompatibleProvider.CreateCustom(), server, ReasoningLevel.Low));
        Assert.Equal(new string?[] { "low", null }, server.Requests.Select(r => Effort(r.Body)).ToArray());
    }

    [Fact]
    public async Task Other_errors_are_not_retried()
    {
        await using var server = new FakeLlmServer { Handler = _ => new FakeResponse.Status(401) };

        var error = await Assert.ThrowsAsync<LlmException>(() => Drain(OpenAiCompatibleProvider.CreateCustom(), server, ReasoningLevel.Minimal));

        Assert.Equal(LlmErrorKind.InvalidKey, error.Kind);
        Assert.Equal(1, server.GenerationCount);
    }

    private static string? Effort(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.TryGetProperty("reasoning_effort", out var value) ? value.GetString() : null;
    }

    private static async Task<string> Drain(ILlmProvider provider, FakeLlmServer server, ReasoningLevel level)
    {
        var request = new LlmRequest("gpt-test", "s", null, "u", 200, TimeSpan.FromSeconds(8), Reasoning: level);
        var text = new StringBuilder();
        await foreach (var item in provider.StreamAsync(new LlmConnection("k", server.OpenAiUri), request, CancellationToken.None))
        {
            text.Append(item.Text);
        }

        return text.ToString();
    }
}

public class TokenFieldTests
{
    private const string Rejection =
        """{"error":{"message":"Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.","type":"invalid_request_error","param":"max_tokens","code":"unsupported_parameter"}}""";

    [Fact]
    public async Task Switches_to_max_completion_tokens_and_remembers()
    {
        // Так отвечают новые модели GPT, в том числе через прокси вроде ProxyAPI.
        await using var server = new FakeLlmServer
        {
            Handler = request => request.Body.Contains("\"max_tokens\"", StringComparison.Ordinal)
                ? new FakeResponse.Status(400, Body: Rejection)
                : new FakeResponse.Stream(["готово"]),
        };
        var provider = OpenAiCompatibleProvider.CreateCustom();
        var request = new LlmRequest("openai/gpt-6.2-sol", "s", null, "u", 700, TimeSpan.FromSeconds(8), Reasoning: ReasoningLevel.Low);
        var connection = new LlmConnection("k", server.OpenAiUri);

        Assert.Equal("готово", await Drain(provider, connection, request));
        var bodies = server.Requests.Select(r => r.Body).ToList();
        Assert.Equal(2, bodies.Count);
        Assert.Contains("\"max_tokens\":700", bodies[0]);
        Assert.Contains("\"max_completion_tokens\":700", bodies[1]);
        Assert.Contains("\"reasoning_effort\":\"low\"", bodies[1]);

        await Drain(provider, connection, request);
        Assert.Equal(3, server.GenerationCount);
        Assert.Contains("\"max_completion_tokens\"", server.Requests.Last().Body);
    }

    [Fact]
    public void Recognizes_rejected_parameter_from_message_without_param_field()
    {
        var error = ProviderSupport.FromResponse(400, null, "X",
            """{"error":{"message":"Use max_completion_tokens instead of max_tokens","type":"invalid_request_error"}}""", "url");
        Assert.Equal("max_tokens", error.Parameter);
        Assert.Equal(LlmErrorKind.BadRequest, error.Kind);
    }

    private static async Task<string> Drain(ILlmProvider provider, LlmConnection connection, LlmRequest request)
    {
        var text = new System.Text.StringBuilder();
        await foreach (var item in provider.StreamAsync(connection, request, CancellationToken.None))
        {
            text.Append(item.Text);
        }

        return text.ToString();
    }
}
