using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SteelCue.TestServer;

public sealed record RecordedRequest(string Method, string Path, IReadOnlyDictionary<string, string> Headers, string Body);

public abstract record FakeResponse
{
    /// <summary>Нормальный потоковый ответ.</summary>
    public sealed record Stream(string[] Chunks, int DelayMs = 5, string Finish = "stop") : FakeResponse;

    public sealed record Status(int Code, string? RetryAfter = null, string? Body = null) : FakeResponse;

    /// <summary>Отдаёт часть ответа и замолкает, не закрывая соединение.</summary>
    public sealed record Stall(string[] Chunks) : FakeResponse;

    /// <summary>Отдаёт часть ответа и обрывает соединение.</summary>
    public sealed record Drop(string[] Chunks) : FakeResponse;
}

/// <summary>
/// Локальный HTTP-сервер с протоколами OpenAI и Anthropic. Настоящие SDK работают с ним
/// как с облаком, поэтому ошибки и потоковую передачу можно проверить без ключей.
/// </summary>
public sealed class FakeLlmServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public FakeLlmServer(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public Uri BaseUri => new($"http://127.0.0.1:{Port}");

    public Uri OpenAiUri => new($"http://127.0.0.1:{Port}/v1");

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    public Func<RecordedRequest, FakeResponse> Handler { get; set; } =
        _ => new FakeResponse.Stream(["Короткий ", "ответ ", "от ", "сервера."]);

    public string[] ModelIds { get; set; } = ["test-model-a", "test-model-b"];

    public int GenerationCount => Requests.Count(r => r.Method == "POST");

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _loop.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or SocketException)
        {
        }

        _stop.Dispose();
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

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                var stream = client.GetStream();
                var request = await ReadRequestAsync(stream);
                if (request is null)
                {
                    return;
                }

                Requests.Enqueue(request);

                if (request.Method == "GET" && request.Path.Contains("/models", StringComparison.Ordinal))
                {
                    await WriteModelsAsync(stream, request);
                    return;
                }

                var isAnthropic = request.Path.Contains("/messages", StringComparison.Ordinal);
                switch (Handler(request))
                {
                    case FakeResponse.Status status:
                        await WriteStatusAsync(stream, status);
                        break;
                    case FakeResponse.Stream ok:
                        await WriteSseHeadersAsync(stream);
                        await WriteChunksAsync(stream, ok.Chunks, ok.DelayMs, isAnthropic);
                        await WriteFinishAsync(stream, ok.Finish, isAnthropic);
                        break;
                    case FakeResponse.Stall stall:
                        await WriteSseHeadersAsync(stream);
                        await WriteChunksAsync(stream, stall.Chunks, 1, isAnthropic);
                        await Task.Delay(Timeout.Infinite, _stop.Token);
                        break;
                    case FakeResponse.Drop drop:
                        await WriteSseHeadersAsync(stream);
                        await WriteChunksAsync(stream, drop.Chunks, 1, isAnthropic);
                        client.Client.LingerState = new LingerOption(true, 0);
                        client.Client.Close();
                        break;
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // Клиент отменил запрос или сервер остановлен.
            }
        }
    }

    private static async Task<RecordedRequest?> ReadRequestAsync(NetworkStream stream)
    {
        var buffer = new List<byte>(8192);
        var chunk = new byte[8192];
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(chunk);
            if (read == 0)
            {
                return null;
            }

            buffer.AddRange(chunk.AsSpan(0, read));
            headerEnd = FindHeaderEnd(buffer);
        }

        var headerText = Encoding.ASCII.GetString(buffer.GetRange(0, headerEnd).ToArray());
        var lines = headerText.Split("\r\n");
        var requestLine = lines[0].Split(' ');
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0)
            {
                headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
        }

        var bodyStart = headerEnd + 4;
        var length = headers.TryGetValue("Content-Length", out var value) ? int.Parse(value) : 0;
        while (buffer.Count - bodyStart < length)
        {
            var read = await stream.ReadAsync(chunk);
            if (read == 0)
            {
                break;
            }

            buffer.AddRange(chunk.AsSpan(0, read));
        }

        var body = length > 0 ? Encoding.UTF8.GetString(buffer.GetRange(bodyStart, length).ToArray()) : string.Empty;
        return new RecordedRequest(requestLine[0], requestLine[1], headers, body);
    }

    private static int FindHeaderEnd(List<byte> data)
    {
        for (var i = 0; i + 3 < data.Count; i++)
        {
            if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10)
            {
                return i;
            }
        }

        return -1;
    }

    private async Task WriteModelsAsync(NetworkStream stream, RecordedRequest request)
    {
        var auth = request.Headers.GetValueOrDefault("Authorization") ?? request.Headers.GetValueOrDefault("x-api-key") ?? string.Empty;
        if (auth.Contains("bad-key", StringComparison.Ordinal))
        {
            await WriteStatusAsync(stream, new FakeResponse.Status(401));
            return;
        }

        object payload = request.Headers.ContainsKey("anthropic-version")
            ? new
            {
                data = ModelIds.Select(id => new
                {
                    type = "model",
                    id,
                    display_name = id,
                    created_at = "2026-01-01T00:00:00Z",
                }),
                has_more = false,
                first_id = ModelIds.FirstOrDefault(),
                last_id = ModelIds.LastOrDefault(),
            }
            : new
            {
                @object = "list",
                data = ModelIds.Select(id => new { id, @object = "model", created = 1, owned_by = "test" }),
            };

        var json = JsonSerializer.SerializeToUtf8Bytes(payload);
        var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(json);
    }

    private static async Task WriteStatusAsync(NetworkStream stream, FakeResponse.Status status)
    {
        var body = Encoding.UTF8.GetBytes(status.Body ?? "{\"type\":\"error\",\"error\":{\"type\":\"test_error\",\"message\":\"test failure\"}}");
        var retry = status.RetryAfter is null ? string.Empty : $"Retry-After: {status.RetryAfter}\r\nx-should-retry: false\r\n";
        var shouldRetry = status.RetryAfter is null ? "x-should-retry: false\r\n" : string.Empty;
        var head = $"HTTP/1.1 {status.Code} Test\r\nContent-Type: application/json\r\n{retry}{shouldRetry}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(body);
    }

    private static Task WriteSseHeadersAsync(NetworkStream stream) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n")).AsTask();

    private async Task WriteChunksAsync(NetworkStream stream, string[] chunks, int delayMs, bool anthropic)
    {
        if (anthropic)
        {
            await WriteEventAsync(stream, "message_start", new
            {
                type = "message_start",
                message = new
                {
                    id = "msg_test",
                    type = "message",
                    role = "assistant",
                    model = "test-model",
                    content = Array.Empty<object>(),
                    stop_reason = (string?)null,
                    stop_sequence = (string?)null,
                    usage = new { input_tokens = 10, output_tokens = 1 },
                },
            });
            await WriteEventAsync(stream, "content_block_start", new
            {
                type = "content_block_start",
                index = 0,
                content_block = new { type = "text", text = string.Empty },
            });
        }

        foreach (var text in chunks)
        {
            if (anthropic)
            {
                await WriteEventAsync(stream, "content_block_delta", new
                {
                    type = "content_block_delta",
                    index = 0,
                    delta = new { type = "text_delta", text },
                });
            }
            else
            {
                await WriteDataAsync(stream, new
                {
                    id = "chatcmpl-test",
                    @object = "chat.completion.chunk",
                    created = 1,
                    model = "test-model",
                    choices = new[] { new { index = 0, delta = new { role = "assistant", content = text }, finish_reason = (string?)null } },
                });
            }

            await Task.Delay(delayMs, _stop.Token);
        }
    }

    private static async Task WriteFinishAsync(NetworkStream stream, string finish, bool anthropic)
    {
        if (anthropic)
        {
            var stopReason = finish switch
            {
                "length" => "max_tokens",
                "refusal" => "refusal",
                _ => "end_turn",
            };

            await WriteEventAsync(stream, "content_block_stop", new { type = "content_block_stop", index = 0 });
            await WriteEventAsync(stream, "message_delta", new
            {
                type = "message_delta",
                delta = new { stop_reason = stopReason, stop_sequence = (string?)null },
                usage = new { output_tokens = 5 },
            });
            await WriteEventAsync(stream, "message_stop", new { type = "message_stop" });
            return;
        }

        await WriteDataAsync(stream, new
        {
            id = "chatcmpl-test",
            @object = "chat.completion.chunk",
            created = 1,
            model = "test-model",
            choices = new[] { new { index = 0, delta = new { }, finish_reason = finish } },
        });
        await stream.WriteAsync("data: [DONE]\n\n"u8.ToArray());
    }

    private static Task WriteEventAsync(NetworkStream stream, string name, object payload) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes($"event: {name}\ndata: {JsonSerializer.Serialize(payload)}\n\n")).AsTask();

    private static Task WriteDataAsync(NetworkStream stream, object payload) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(payload)}\n\n")).AsTask();
}
