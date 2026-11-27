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
