namespace SteelCue.Core.Llm;

public enum LlmErrorKind
{
    NotConfigured,
    InvalidKey,

    /// <summary>На счёте API закончились средства или исчерпан лимит расходов.</summary>
    QuotaExceeded,
    Forbidden,
    RateLimited,
    Network,
    Timeout,
    ModelNotFound,
    BadRequest,
    ServerError,
    Refused,
    Unknown,
}

/// <summary>Ошибка провайдера с безопасным для показа текстом (без тела ответа и ключей).</summary>
public sealed class LlmException : Exception
{
    public LlmException(LlmErrorKind kind, string userMessage, TimeSpan? retryAfter = null, int? statusCode = null)
        : base(userMessage)
    {
        Kind = kind;
        RetryAfter = retryAfter;
        StatusCode = statusCode;
    }

    public LlmErrorKind Kind { get; }

    public TimeSpan? RetryAfter { get; }

    public int? StatusCode { get; }

    /// <summary>Параметр запроса, который отклонил сервер (например, max_tokens), если сервер его назвал.</summary>
    public string? Parameter { get; init; }
}

/// <summary>Параметры подключения. Намеренно не record: ключ не должен попасть в ToString.</summary>
public sealed class LlmConnection
{
    public LlmConnection(string? apiKey, Uri? endpoint = null)
    {
        ApiKey = apiKey;
        Endpoint = endpoint;
    }

    public string? ApiKey { get; }

    public Uri? Endpoint { get; }

    public override string ToString() => $"LlmConnection(endpoint={Endpoint?.Host ?? "default"})";
}

public sealed record LlmModelInfo(string Id, string DisplayName);

/// <param name="SystemPrompt">Инструкция для модели.</param>
/// <param name="StableContext">Тема и справка: меняются редко, подходят для кеширования промпта.</param>
/// <param name="UserPrompt">Расшифровка и последний вопрос.</param>
public sealed record LlmRequest(
    string Model,
    string SystemPrompt,
    string? StableContext,
    string UserPrompt,
    int MaxOutputTokens,
    TimeSpan IdleTimeout,
    bool PreferFast = false,
    IReadOnlyList<LlmImage>? Images = null,
    ReasoningLevel Reasoning = ReasoningLevel.Auto);

/// <summary>Глубина размышлений моделей с рассуждением: меньше — быстрее ответ, больше — точнее на сложных задачах.</summary>
public enum ReasoningLevel
{
    /// <summary>Не передавать: модель думает столько, сколько задано у неё по умолчанию.</summary>
    Auto,
    Minimal,
    Low,
    Medium,
    High,
}

/// <summary>Изображение для модели (снимок экрана). Хранится только в памяти.</summary>
public sealed record LlmImage(string MediaType, byte[] Data, int Width, int Height)
{
    public string ToDataUri() => $"data:{MediaType};base64,{Convert.ToBase64String(Data)}";

    public override string ToString() => $"LlmImage({MediaType}, {Width}x{Height}, {Data.Length} bytes)";
}

public enum LlmFinishReason
{
    Completed,
    Truncated,
}

/// <summary>Элемент потока: кусок текста либо признак завершения.</summary>
public readonly record struct LlmStreamItem(string? Text, LlmFinishReason? Finish)
{
    public static LlmStreamItem Delta(string text) => new(text, null);

    public static LlmStreamItem Done(LlmFinishReason reason) => new(null, reason);
}

public sealed record LlmProviderTraits(bool RequiresApiKey, bool RequiresEndpoint);

/// <summary>Единый интерфейс провайдера. Новый провайдер — новый класс плюс регистрация в каталоге.</summary>
public interface ILlmProvider
{
    string Id { get; }

    string DisplayName { get; }

    LlmProviderTraits Traits { get; }

    /// <summary>Модель, которую стоит предложить, если пользователь ещё ничего не выбрал.</summary>
    string? SuggestedModel { get; }

    Task<IReadOnlyList<LlmModelInfo>> ListModelsAsync(LlmConnection connection, CancellationToken cancellationToken);

    /// <summary>
    /// Заранее открывает соединение (TCP и TLS), пока собеседник ещё говорит,
    /// чтобы первый токен ответа пришёл быстрее. Данные не передаются.
    /// </summary>
    Task WarmUpAsync(LlmConnection connection, CancellationToken cancellationToken) => Task.CompletedTask;

    IAsyncEnumerable<LlmStreamItem> StreamAsync(
        LlmConnection connection,
        LlmRequest request,
        CancellationToken cancellationToken);
}

public sealed class LlmProviderRegistry
{
    private readonly Dictionary<string, ILlmProvider> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ILlmProvider> _ordered = [];

    public LlmProviderRegistry(IEnumerable<ILlmProvider> providers)
    {
        foreach (var provider in providers)
        {
            _providers.Add(provider.Id, provider);
            _ordered.Add(provider);
        }
    }

    public IReadOnlyList<ILlmProvider> All => _ordered;

    public ILlmProvider? Find(string? id) =>
        id is not null && _providers.TryGetValue(id, out var provider) ? provider : null;
}

/// <summary>Таймер простоя потока: срабатывает, если от сервера долго нет ни одного события.</summary>
public sealed class StreamWatchdog : IDisposable
{
    private readonly CancellationToken _outer;
    private readonly CancellationTokenSource _linked;
    private readonly TimeSpan _idleTimeout;

    public StreamWatchdog(TimeSpan idleTimeout, CancellationToken outer)
    {
        _outer = outer;
        _idleTimeout = idleTimeout;
        _linked = CancellationTokenSource.CreateLinkedTokenSource(outer);
        _linked.CancelAfter(idleTimeout);
    }

    public CancellationToken Token => _linked.Token;

    public bool TimedOut => _linked.IsCancellationRequested && !_outer.IsCancellationRequested;

    public void Touch()
    {
        if (!_linked.IsCancellationRequested)
        {
            _linked.CancelAfter(_idleTimeout);
        }
    }

    public void Dispose() => _linked.Dispose();
}
