using SteelCue.Core.Llm;
using SteelCue.Providers;
using SteelCue.TestServer;

namespace SteelCue.Tests;

/// <summary>Причина ошибки берётся из кода в ответе сервиса, а текст ответа пользователю не показывается.</summary>
public class ErrorReasonTests
{
    [Theory]
    [InlineData("openai", 429, """{"error":{"message":"You exceeded your current quota","type":"insufficient_quota","code":"insufficient_quota"}}""", LlmErrorKind.QuotaExceeded, "закончились средства")]
    [InlineData("openai", 429, """{"error":{"message":"Rate limit reached","type":"requests","code":"rate_limit_exceeded"}}""", LlmErrorKind.RateLimited, "слишком много запросов")]
    [InlineData("openai", 404, """{"error":{"message":"The model does not exist","type":"invalid_request_error","code":"model_not_found"}}""", LlmErrorKind.ModelNotFound, "недоступна вашему ключу")]
    [InlineData("anthropic", 400, """{"type":"error","error":{"type":"invalid_request_error","message":"Your credit balance is too low to access the Anthropic API."}}""", LlmErrorKind.QuotaExceeded, "закончились средства")]
    [InlineData("anthropic", 429, """{"type":"error","error":{"type":"rate_limit_error","message":"Number of request tokens has exceeded your rate limit"}}""", LlmErrorKind.RateLimited, "слишком много запросов")]
    [InlineData("anthropic", 529, """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""", LlmErrorKind.ServerError, "перегружен")]
    public async Task Explains_exact_reason(string kind, int status, string body, LlmErrorKind expected, string text)
    {
        await using var server = new FakeLlmServer { Handler = _ => new FakeResponse.Status(status, Body: body) };
        ILlmProvider provider = kind == "openai" ? OpenAiCompatibleProvider.CreateCustom() : new AnthropicProvider();
        var connection = new LlmConnection("k", kind == "openai" ? server.OpenAiUri : server.BaseUri);

        var error = await Assert.ThrowsAsync<LlmException>(async () =>
        {
            await foreach (var _ in provider.StreamAsync(connection, new LlmRequest("m", "s", null, "u", 100, TimeSpan.FromSeconds(8)), CancellationToken.None))
            {
            }
        });

        Assert.Equal(expected, error.Kind);
        Assert.Contains(text, error.Message);
        Assert.DoesNotContain("exceeded", error.Message);
        Assert.DoesNotContain("credit balance", error.Message);
    }

    [Fact]
    public void Unknown_body_falls_back_to_status()
    {
        var error = ProviderSupport.FromResponse(429, null, "X", "not json", "url");
        Assert.Equal(LlmErrorKind.RateLimited, error.Kind);
        Assert.Equal((null, null, null, null), ProviderSupport.ParseError("{\"ok\":true}"));
    }
}
