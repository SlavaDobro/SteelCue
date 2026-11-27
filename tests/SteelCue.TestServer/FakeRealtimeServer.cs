using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SteelCue.TestServer;

/// <summary>
/// Локальный сервер с протоколом OpenAI Realtime: простое определение речи по громкости,
/// расшифровка заданным текстом и потоковые текстовые ответы.
/// </summary>
public sealed class FakeRealtimeServer : IAsyncDisposable
{
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentBag<TcpClient> _clients = [];
    private readonly Task _loop;
    private long _audioBytes;
    private int _connections;

    public FakeRealtimeServer(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public Uri Endpoint => new($"ws://127.0.0.1:{Port}/v1/realtime");

    public string Transcript { get; set; } = "Какой у вас опыт работы с Kubernetes?";

    public string[] AnswerChunks { get; set; } = ["Краткий ", "ответ ", "Realtime."];

    /// <summary>Ответ начинается и замирает до response.cancel.</summary>
    public bool StallResponses { get; set; }

    public ConcurrentQueue<JsonObject> Messages { get; } = new();

    public ConcurrentQueue<string> AuthorizationHeaders { get; } = new();

    public ConcurrentQueue<string> RequestPaths { get; } = new();

    public long AudioBytes => Interlocked.Read(ref _audioBytes);

    public int Connections => Volatile.Read(ref _connections);

    public IEnumerable<JsonObject> OfType(string type) => Messages.Where(m => (string?)m["type"] == type);

    /// <summary>Резко обрывает все соединения (имитация потери сети).</summary>
    public void DropAll()
    {
        foreach (var client in _clients)
        {
            // После Dispose у TcpClient свойство Client равно null.
            if (client.Client is not { } socket)
            {
                continue;
            }

            try
            {
                socket.LingerState = new LingerOption(true, 0);
                socket.Close();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        DropAll();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or SocketException)
        {
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_stop.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }

            _clients.Add(client);
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            var headers = await ReadHeadersAsync(stream);
            if (headers is null)
            {
                return;
            }

            var auth = headers.GetValueOrDefault("Authorization") ?? string.Empty;
            AuthorizationHeaders.Enqueue(auth);
            RequestPaths.Enqueue(headers.GetValueOrDefault(":path") ?? string.Empty);

            if (auth.Contains("bad-key", StringComparison.Ordinal))
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 401 Unauthorized\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                return;
            }

            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(headers["Sec-WebSocket-Key"] + WebSocketGuid)));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));

            Interlocked.Increment(ref _connections);
            using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
            await new Session(this, socket).RunAsync(_stop.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            client.Dispose();
        }
    }

    private static async Task<Dictionary<string, string>?> ReadHeadersAsync(NetworkStream stream)
    {
        var data = new List<byte>();
        var buffer = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(buffer) == 0)
            {
                return null;
            }

            data.Add(buffer[0]);
            var n = data.Count;
            if (n >= 4 && data[n - 4] == 13 && data[n - 3] == 10 && data[n - 2] == 13 && data[n - 1] == 10)
            {
                break;
            }
        }

        var lines = Encoding.ASCII.GetString(data.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [":path"] = lines[0].Split(' ')[1],
        };

        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        return headers;
    }

    private sealed class Session
    {
        private const int ChunkSamples = 2400;
        private const int SilenceChunksToStop = 5;

        private readonly FakeRealtimeServer _server;
        private readonly WebSocket _socket;
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly List<short> _pending = [];
        private bool _speaking;
        private int _quietChunks;
        private int _items;
        private int _responses;
        private string? _activeResponse;

        public Session(FakeRealtimeServer server, WebSocket socket)
        {
            _server = server;
            _socket = socket;
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            var buffer = new byte[1 << 16];
            var message = new MemoryStream();
            while (_socket.State == WebSocketState.Open)
            {
                var result = await _socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                var json = JsonNode.Parse(message.ToArray())!.AsObject();
                message.SetLength(0);
                await HandleAsync(json);
            }
        }

        private async Task HandleAsync(JsonObject message)
        {
            var type = (string?)message["type"];
            if (type == "input_audio_buffer.append")
            {
                var bytes = Convert.FromBase64String((string)message["audio"]!);
                Interlocked.Add(ref _server._audioBytes, bytes.Length);
                await ProcessAudioAsync(bytes);
                return;
            }

            _server.Messages.Enqueue(message);
            switch (type)
            {
                case "session.update":
                    await SendAsync(new { type = "session.updated", session = new { type = "realtime" } });
                    break;
                case "input_audio_buffer.clear":
                    _pending.Clear();
                    await SendAsync(new { type = "input_audio_buffer.cleared" });
                    break;
                case "response.create":
                    if (_activeResponse is not null)
                    {
                        await SendAsync(new { type = "error", error = new { type = "invalid_request_error", code = "conversation_already_has_active_response", message = "busy" } });
                        break;
                    }

                    _activeResponse = $"resp_{++_responses}";
                    await SendAsync(new { type = "response.created", response = new { id = _activeResponse, status = "in_progress" } });
                    _ = Task.Run(() => StreamResponseAsync(_activeResponse));
                    break;
                case "response.cancel":
                    if (_activeResponse is { } id)
                    {
                        _activeResponse = null;
                        await SendAsync(new { type = "response.done", response = new { id, status = "cancelled" } });
                    }

                    break;
            }
        }

        private async Task StreamResponseAsync(string id)
        {
            var chunks = _server.StallResponses ? _server.AnswerChunks.Take(1) : _server.AnswerChunks;
            foreach (var chunk in chunks)
            {
                await Task.Delay(20);
                if (_activeResponse != id)
                {
                    return;
                }

                await SendAsync(new { type = "response.output_text.delta", response_id = id, delta = chunk });
            }

            if (_server.StallResponses || _activeResponse != id)
            {
                return;
            }

            _activeResponse = null;
            await SendAsync(new { type = "response.done", response = new { id, status = "completed" } });
        }

        private async Task ProcessAudioAsync(byte[] bytes)
        {
            for (var i = 0; i + 1 < bytes.Length; i += 2)
            {
                _pending.Add(BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(i)));
            }

            while (_pending.Count >= ChunkSamples)
            {
                var sum = 0.0;
                for (var i = 0; i < ChunkSamples; i++)
                {
                    var value = _pending[i] / 32768.0;
                    sum += value * value;
                }

                _pending.RemoveRange(0, ChunkSamples);
                var loud = Math.Sqrt(sum / ChunkSamples) > 0.02;

                if (loud && !_speaking)
                {
                    _speaking = true;
                    _quietChunks = 0;
                    _items++;
                    await SendAsync(new { type = "input_audio_buffer.speech_started", item_id = Item, audio_start_ms = 0 });
                }
                else if (_speaking && !loud && ++_quietChunks >= SilenceChunksToStop)
                {
                    _speaking = false;
                    await SendAsync(new { type = "input_audio_buffer.speech_stopped", item_id = Item, audio_end_ms = 0 });
                    await SendAsync(new { type = "input_audio_buffer.committed", item_id = Item });
                    var half = _server.Transcript.Length / 2;
                    await SendAsync(new { type = "conversation.item.input_audio_transcription.delta", item_id = Item, content_index = 0, delta = _server.Transcript[..half] });
                    await SendAsync(new { type = "conversation.item.input_audio_transcription.delta", item_id = Item, content_index = 0, delta = _server.Transcript[half..] });
                    await SendAsync(new { type = "conversation.item.input_audio_transcription.completed", item_id = Item, content_index = 0, transcript = _server.Transcript });
                }
                else if (loud)
                {
                    _quietChunks = 0;
                }
            }
        }

        private string Item => $"item_{_items}";

        private async Task SendAsync(object payload)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
            await _send.WaitAsync();
            try
            {
                if (_socket.State == WebSocketState.Open)
                {
                    await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException)
            {
            }
            finally
            {
                _send.Release();
            }
        }
    }
}
