using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Llm;

namespace SteelCue.Providers.Realtime;

public sealed record RealtimeOptions(
    Uri Endpoint,
    string? ApiKey,
    string Model,
    string Instructions,
    string TranscriptionModel,
    string? Language,
    int SilenceDurationMs);

/// <summary>
/// WebSocket-клиент OpenAI Realtime (GA). Модель получает звук напрямую и отвечает текстом.
/// Автоматические ответы отключены (create_response: false): ответ запрашивается только
/// тогда, когда приложение решило, что прозвучал вопрос.
/// </summary>
public sealed class OpenAiRealtimeClient : IAsyncDisposable
{
    public const int SampleRate = 24_000;
    public static readonly Uri OfficialEndpoint = new("wss://api.openai.com/v1/realtime");

    private const string Name = "OpenAI Realtime";
    private const int MaxQueuedAudioChunks = 300;

    private readonly ClientWebSocket _socket = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly Channel<string> _audio = Channel.CreateBounded<string>(
        new BoundedChannelOptions(MaxQueuedAudioChunks) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _sessionReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _receiveLoop;
    private Task? _audioLoop;
    private int _closed;

    private OpenAiRealtimeClient()
    {
    }

    public event Action<string>? SpeechStarted;

    public event Action<string>? SpeechStopped;

    public event Action<string, string>? TranscriptDelta;

    public event Action<string, string>? TranscriptCompleted;

    public event Action<string>? TranscriptFailed;

    public event Action<string>? ResponseCreated;

    public event Action<string?, string>? ResponseTextDelta;

    public event Action<string?, string>? ResponseDone;

    public event Action<string, string>? ServerError;

    /// <summary>Соединение закрылось не по нашей инициативе.</summary>
    public event Action<LlmException>? Closed;

    public DateTimeOffset ConnectedAt { get; private set; }

    public bool IsOpen => _socket.State == WebSocketState.Open && Volatile.Read(ref _closed) == 0;

    public static async Task<OpenAiRealtimeClient> ConnectAsync(RealtimeOptions options, CancellationToken cancellationToken)
    {
        var client = new OpenAiRealtimeClient();
        try
        {
            await client.OpenAsync(options, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Дописывает PCM16 24 кГц моно. Не блокирует: при перегрузке сети теряются самые старые куски.</summary>
    public void AppendAudio(ReadOnlySpan<byte> pcm16)
    {
        if (!IsOpen || pcm16.IsEmpty)
        {
            return;
        }

        var json = "{\"type\":\"input_audio_buffer.append\",\"audio\":\"" + Convert.ToBase64String(pcm16) + "\"}";
        _audio.Writer.TryWrite(json);
    }

    public Task ClearAudioAsync(CancellationToken cancellationToken) =>
        SendAsync(new JsonObject { ["type"] = "input_audio_buffer.clear" }, cancellationToken);

    public Task CreateResponseAsync(string instructions, CancellationToken cancellationToken) =>
        SendAsync(new JsonObject
        {
            ["type"] = "response.create",
            ["response"] = new JsonObject
            {
                ["output_modalities"] = new JsonArray("text"),
                ["instructions"] = instructions,
            },
        }, cancellationToken);

    public Task CancelResponseAsync(CancellationToken cancellationToken) =>
        SendAsync(new JsonObject { ["type"] = "response.cancel" }, cancellationToken);

    /// <summary>Добавляет в разговор снимок экрана (input_image, data URI).</summary>
    public Task AddImageAsync(string dataUri, CancellationToken cancellationToken) =>
        SendAsync(new JsonObject
        {
            ["type"] = "conversation.item.create",
            ["item"] = new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "input_image",
                    ["image_url"] = dataUri,
                    ["detail"] = "high",
                }),
            },
        }, cancellationToken);

    /// <summary>Добавляет в разговор текст (например, расшифровку до переподключения).</summary>
    public Task AddContextAsync(string text, CancellationToken cancellationToken) =>
        SendAsync(new JsonObject
        {
            ["type"] = "conversation.item.create",
            ["item"] = new JsonObject
            {
                ["type"] = "message",
                ["role"] = "user",
                ["content"] = new JsonArray(new JsonObject { ["type"] = "input_text", ["text"] = text }),
            },
        }, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _closed, 1);
        _audio.Writer.TryComplete();
        await _stop.CancelAsync().ConfigureAwait(false);

        if (_socket.State == WebSocketState.Open)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        foreach (var loop in new[] { _receiveLoop, _audioLoop })
        {
            if (loop is null)
            {
                continue;
            }

            try
            {
                await loop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }
        }

        _socket.Dispose();
        _sendLock.Dispose();
        _stop.Dispose();
    }

    private async Task OpenAsync(RealtimeOptions options, CancellationToken cancellationToken)
    {
        if (!IsSafeEndpoint(options.Endpoint))
        {
            throw new LlmException(LlmErrorKind.NotConfigured,
                "Адрес Realtime должен использовать wss://. Открытый ws:// разрешён только для этого компьютера и локальной сети.");
        }

        var official = options.Endpoint.Host.Equals(OfficialEndpoint.Host, StringComparison.OrdinalIgnoreCase);
        if (official && string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new LlmException(LlmErrorKind.NotConfigured, "Для режима Realtime добавьте API-ключ OpenAI в настройках.");
        }

        var uri = new UriBuilder(options.Endpoint) { Query = "model=" + Uri.EscapeDataString(options.Model) }.Uri;
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            _socket.Options.SetRequestHeader("Authorization", "Bearer " + options.ApiKey);
        }

        _socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        _socket.Options.CollectHttpResponseDetails = true;

        using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectTimeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await _socket.ConnectAsync(uri, connectTimeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw ProviderSupport.Timeout_(Name);
        }
        catch (WebSocketException) when (_socket.HttpStatusCode is not 0 and not HttpStatusCode.SwitchingProtocols)
        {
            throw ProviderSupport.FromStatus((int)_socket.HttpStatusCode, null, Name);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException)
        {
            throw ProviderSupport.Network(Name);
        }

        ConnectedAt = DateTimeOffset.UtcNow;
        _receiveLoop = Task.Run(ReceiveLoopAsync);
        _audioLoop = Task.Run(AudioLoopAsync);

        await SendAsync(BuildSessionUpdate(options), cancellationToken).ConfigureAwait(false);
        try
        {
            await _sessionReady.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw ProviderSupport.Timeout_(Name);
        }

        Diag.Info("Realtime", "Сессия Realtime открыта.");
    }

    internal static JsonObject BuildSessionUpdate(RealtimeOptions options)
    {
        var transcription = new JsonObject { ["model"] = options.TranscriptionModel };
        if (!string.IsNullOrWhiteSpace(options.Language))
        {
            transcription["language"] = options.Language;
        }

        return new JsonObject
        {
            ["type"] = "session.update",
            ["session"] = new JsonObject
            {
                ["type"] = "realtime",
                ["instructions"] = options.Instructions,
                ["output_modalities"] = new JsonArray("text"),
                ["audio"] = new JsonObject
                {
                    ["input"] = new JsonObject
                    {
                        ["format"] = new JsonObject { ["type"] = "audio/pcm", ["rate"] = SampleRate },
                        ["transcription"] = transcription,
                        ["turn_detection"] = new JsonObject
                        {
                            ["type"] = "server_vad",
                            ["threshold"] = 0.5,
                            ["prefix_padding_ms"] = 300,
                            ["silence_duration_ms"] = Math.Clamp(options.SilenceDurationMs, 200, 3000),
                            // Модель не отвечает на каждую фразу: приложение само решает, когда нужен ответ.
                            ["create_response"] = false,
                            ["interrupt_response"] = false,
                        },
                    },
                },
            },
        };
    }

    internal static bool IsSafeEndpoint(Uri endpoint)
    {
        if (endpoint.Scheme == "wss")
        {
            return true;
        }

        return endpoint.Scheme == "ws"
               && ProviderSupport.IsSafeEndpoint(new UriBuilder(endpoint) { Scheme = Uri.UriSchemeHttp }.Uri);
    }

    private async Task SendAsync(JsonObject payload, CancellationToken cancellationToken) =>
        await SendTextAsync(payload.ToJsonString(), cancellationToken).ConfigureAwait(false);

    private async Task SendTextAsync(string text, CancellationToken cancellationToken)
    {
        if (!IsOpen)
        {
            throw ProviderSupport.Network(Name);
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            throw ProviderSupport.Network(Name);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task AudioLoopAsync()
    {
        try
        {
            await foreach (var message in _audio.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                await SendTextAsync(message, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (LlmException ex)
        {
            SignalClosed(ex);
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = ArrayPool<byte>.Shared.Rent(1 << 16);
        var message = new MemoryStream();
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var result = await _socket.ReceiveAsync(buffer, _stop.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    SignalClosed(ProviderSupport.Network(Name));
                    return;
                }

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                try
                {
                    Dispatch(message.GetBuffer().AsMemory(0, (int)message.Length));
                }
                catch (JsonException)
                {
                    Diag.Warn("Realtime", "Получено сообщение в неизвестном формате.");
                }

                message.SetLength(0);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
        {
            SignalClosed(ProviderSupport.Network(Name));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void Dispatch(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var type = Str(root, "type");

        switch (type)
        {
            case "session.updated":
                _sessionReady.TrySetResult();
                break;
            case "input_audio_buffer.speech_started":
                SpeechStarted?.Invoke(Str(root, "item_id") ?? string.Empty);
                break;
            case "input_audio_buffer.speech_stopped":
                SpeechStopped?.Invoke(Str(root, "item_id") ?? string.Empty);
                break;
            case "conversation.item.input_audio_transcription.delta":
                TranscriptDelta?.Invoke(Str(root, "item_id") ?? string.Empty, Str(root, "delta") ?? string.Empty);
                break;
            case "conversation.item.input_audio_transcription.completed":
                TranscriptCompleted?.Invoke(Str(root, "item_id") ?? string.Empty, Str(root, "transcript") ?? string.Empty);
                break;
            case "conversation.item.input_audio_transcription.failed":
                TranscriptFailed?.Invoke(Str(root, "item_id") ?? string.Empty);
                break;
            case "response.created":
                ResponseCreated?.Invoke(root.TryGetProperty("response", out var created) ? Str(created, "id") ?? string.Empty : string.Empty);
                break;
            case "response.output_text.delta" or "response.text.delta":
                ResponseTextDelta?.Invoke(Str(root, "response_id"), Str(root, "delta") ?? string.Empty);
                break;
            case "response.done":
                var status = "completed";
                string? id = null;
                if (root.TryGetProperty("response", out var response))
                {
                    status = Str(response, "status") ?? status;
                    id = Str(response, "id");
                }

                ResponseDone?.Invoke(id, status);
                break;
            case "error":
                var code = "unknown";
                if (root.TryGetProperty("error", out var error))
                {
                    code = Str(error, "code") ?? Str(error, "type") ?? code;
                }

                // Текст ошибки сервера может содержать фрагменты запроса, в журнал пишем только код.
                Diag.Warn("Realtime", $"Ошибка сервера: {code}.");
                if (!_sessionReady.Task.IsCompleted)
                {
                    _sessionReady.TrySetException(new LlmException(LlmErrorKind.BadRequest, $"{Name}: сервер отклонил настройки сессии ({code})."));
                }

                ServerError?.Invoke(code, error.ValueKind == JsonValueKind.Object ? Str(error, "message") ?? string.Empty : string.Empty);
                break;
        }
    }

    private void SignalClosed(LlmException reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _sessionReady.TrySetException(reason);
            Diag.Warn("Realtime", "Соединение Realtime закрыто.");
            Closed?.Invoke(reason);
        }
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
