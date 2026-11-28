using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using SteelCue.Core.Llm;

namespace SteelCue.Providers;

internal static class ProviderSupport
{
    /// <summary>Общий клиент: без общего тайм-аута, потому что поток контролирует StreamWatchdog.</summary>
    public static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10),
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>
    /// Уточняет ошибку по коду причины из тела ответа. Используется только код
    /// (и для Anthropic — признак «низкий баланс»), сам текст ответа никуда не выводится.
    /// </summary>
    public static LlmException FromResponse(int status, TimeSpan? retryAfter, string providerName, string? body, string billingUrl)
    {
        var (code, type, message, param) = ParseError(body);

        // Новые модели принимают только max_completion_tokens: запоминаем, какой параметр отклонён.
        if (param is null && message is not null
            && message.Contains("max_tokens", StringComparison.OrdinalIgnoreCase)
            && message.Contains("max_completion_tokens", StringComparison.OrdinalIgnoreCase))
        {
            param = "max_tokens";
        }

        var noMoney = code is "insufficient_quota" or "billing_hard_limit_reached" or "billing_not_active"
                      || type is "insufficient_quota"
                      || (message?.Contains("credit balance", StringComparison.OrdinalIgnoreCase) ?? false);
        if (noMoney)
        {
            return new LlmException(
                LlmErrorKind.QuotaExceeded,
                $"{providerName}: на счёте API закончились средства или исчерпан лимит расходов. Пополните баланс: {billingUrl}",
                statusCode: status);
        }

        if (status == 429 && (code is "rate_limit_exceeded" || type is "rate_limit_error" or "rate_limit_exceeded" or "requests" or "tokens"))
        {
            return new LlmException(
                LlmErrorKind.RateLimited,
                retryAfter is { } delay
                    ? $"{providerName}: слишком много запросов подряд. Повторите через {Math.Ceiling(delay.TotalSeconds)} с."
                    : $"{providerName}: слишком много запросов подряд. Подождите немного и повторите.",
                retryAfter,
                status);
        }

        if (code is "model_not_found" || type is "not_found_error" && status == 404)
        {
            return new LlmException(LlmErrorKind.ModelNotFound,
                $"{providerName}: эта модель недоступна вашему ключу. Выберите другую в настройках.", statusCode: status);
        }

        if (type is "overloaded_error" || status == 529)
        {
            return new LlmException(LlmErrorKind.ServerError,
                $"{providerName}: сервис перегружен. Повторите через несколько секунд.", statusCode: status);
        }

        var result = FromStatus(status, retryAfter, providerName);
        return param is null
            ? result
            : new LlmException(result.Kind, result.Message, result.RetryAfter, result.StatusCode) { Parameter = param };
    }

    internal static (string? Code, string? Type, string? Message, string? Param) ParseError(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return (null, null, null, null);
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(body);
            if (!document.RootElement.TryGetProperty("error", out var error) || error.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return (null, null, null, null);
            }

            static string? Read(System.Text.Json.JsonElement element, string name) =>
                element.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
                    ? value.GetString()
                    : null;

            return (Read(error, "code"), Read(error, "type"), Read(error, "message"), Read(error, "param"));
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, null, null, null);
        }
    }

    public static LlmException FromStatus(int status, TimeSpan? retryAfter, string providerName) => status switch
    {
        400 or 422 => new LlmException(LlmErrorKind.BadRequest,
            $"{providerName} отклонил запрос. Проверьте модель и настройки.", statusCode: status),
        401 => new LlmException(LlmErrorKind.InvalidKey,
            $"{providerName}: неверный API-ключ.", statusCode: status),
        402 => new LlmException(LlmErrorKind.Forbidden,
            $"{providerName}: недостаточно средств на счёте.", statusCode: status),
        403 => new LlmException(LlmErrorKind.Forbidden,
            $"{providerName}: нет доступа к этой модели или функции.", statusCode: status),
        404 => new LlmException(LlmErrorKind.ModelNotFound,
            $"{providerName}: модель или адрес не найдены.", statusCode: status),
        408 or 504 => new LlmException(LlmErrorKind.Timeout,
            $"{providerName} не ответил вовремя.", statusCode: status),
        429 => new LlmException(LlmErrorKind.RateLimited,
            retryAfter is { } delay
                ? $"{providerName}: превышен лимит запросов. Повторите через {Math.Ceiling(delay.TotalSeconds)} с."
                : $"{providerName}: превышен лимит запросов или квота.",
            retryAfter,
            status),
        >= 500 => new LlmException(LlmErrorKind.ServerError,
            $"{providerName}: сервис временно недоступен (HTTP {status}).", statusCode: status),
        _ => new LlmException(LlmErrorKind.Unknown,
            $"{providerName}: неожиданный ответ (HTTP {status}).", statusCode: status),
    };

    /// <summary>HEAD-запрос без ключа и данных: только устанавливает соединение в общем пуле.</summary>
    public static async Task WarmUpAsync(Uri endpoint, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, new Uri(endpoint.GetLeftPart(UriPartial.Authority)));
            using var response = await Http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            // Прогрев необязателен: при ошибке соединение откроется при запросе.
        }
    }

    public static LlmException Network(string providerName) =>
        new(LlmErrorKind.Network, $"Нет связи с {providerName}. Проверьте интернет или адрес сервера.");

    public static LlmException Timeout_(string providerName) =>
        new(LlmErrorKind.Timeout, $"{providerName} слишком долго не отвечает.");

    public static bool IsNetworkFailure(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or SocketException or IOException)
            {
                return true;
            }
        }

        return false;
    }

    public static TimeSpan? ParseRetryAfter(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds >= 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var date))
        {
            var delta = date - DateTimeOffset.UtcNow;
            return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
        }

        return null;
    }

    /// <summary>Открытый HTTP допускается только внутри компьютера или локальной сети.</summary>
    public static bool IsSafeEndpoint(Uri endpoint)
    {
        if (endpoint.Scheme == Uri.UriSchemeHttps)
        {
            return true;
        }

        if (endpoint.Scheme != Uri.UriSchemeHttp)
        {
            return false;
        }

        if (endpoint.IsLoopback || endpoint.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(endpoint.Host, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var bytes = address.GetAddressBytes();
        return bytes[0] == 10
               || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
               || (bytes[0] == 192 && bytes[1] == 168);
    }
}
