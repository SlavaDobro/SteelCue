using System.Diagnostics;
using System.Text;
using SteelCue.Core.Settings;
using SteelCue.Core.Speech;
using SteelCue.Speech.Whisper;
using SteelCue.TestServer;

// Служебная утилита проверки. В сборку приложения не входит.
//   serve <port> <requests.log>             локальный OpenAI-совместимый сервер
//   download <model>                        скачать модель с проверкой SHA-1
//   transcribe <model> <file.wav> [ru|en|auto] [cpu|gpu]   распознать WAV (16 кГц, моно, 16 бит)
Console.OutputEncoding = Encoding.UTF8;

switch (args.ElementAtOrDefault(0))
{
    case "serve":
        return await ServeAsync(int.Parse(args[1]), args[2]);
    case "download":
        return await DownloadAsync(args[1]);
    case "transcribe":
        return await TranscribeAsync(args[1], args[2], args.ElementAtOrDefault(3) ?? "auto", args.ElementAtOrDefault(4) ?? "auto");
    default:
        Console.Error.WriteLine("Команды: serve, download, transcribe");
        return 2;
}

static async Task<int> ServeAsync(int port, string logPath)
{
    await using var server = new FakeLlmServer(port);
    server.Handler = request =>
    {
        // Снимок экрана в журнал не пишем: вместо base64 только размер.
        var body = System.Text.RegularExpressions.Regex.Replace(
            request.Body,
            "data:image/(jpeg|png);base64,[A-Za-z0-9+/=]+",
            match => $"data:image/{match.Groups[1].Value};base64,<{match.Length} chars>");
        File.AppendAllText(logPath, body + Environment.NewLine);
        if (PracticeReply(request.Body) is { } practice)
        {
            return new FakeResponse.Stream(practice.Chunk(12).Select(c => new string(c)).ToArray(), DelayMs: 15);
        }

        return new FakeResponse.Stream(
            ["Тестовый ", "потоковый ", "ответ: ", "сервер ", "получил ", "вопрос."],
            DelayMs: 60);
    };

    // Рядом, на следующем порту, — сервер с протоколом OpenAI Realtime.
    await using var realtime = new FakeRealtimeServer(port + 1)
    {
        Transcript = "Расскажите, как вы организуете работу команды?",
    };

    Console.WriteLine($"listening {server.OpenAiUri} and {realtime.Endpoint}");
    await Task.Delay(Timeout.Infinite);
    return 0;
}

// Ответы «интервьюера» для проверки окна тренировки.
static string? PracticeReply(string body)
{
    if (!body.Contains("интервьюер и тренер", StringComparison.Ordinal))
    {
        return null;
    }

    if (body.Contains("Дай одну новую задачу", StringComparison.Ordinal))
    {
        return "## Чётность и максимум из трёх\n\nНапишите на Python две функции:\n\n- `is_even(n)` — возвращает `True`, если число чётное;\n" +
               "- `max3(a, b, c)` — возвращает наибольшее из трёх чисел **без** встроенной `max`.\n\nПример:\n\n```python\nis_even(4)   # True\nmax3(1, 7, 3)  # 7\n```";
    }

    if (body.Contains("Проверь решение", StringComparison.Ordinal))
    {
        return "✅ Верно\n\nОбе функции работают. Хорошо, что `is_even` использует `%`.\n\n- Крайний случай: отрицательные числа тоже обрабатываются верно.\n\n" +
               "**Вопрос интервьюера:** как изменится `max3`, если чисел будет произвольное количество?";
    }

    if (body.Contains("подсказку-наводку", StringComparison.Ordinal))
    {
        return "Подумайте, какой остаток даёт чётное число при делении на 2.";
    }

    return "### Эталонное решение\n\n```python\ndef is_even(n):\n    return n % 2 == 0\n\n\ndef max3(a, b, c):\n    best = a\n    if b > best:\n        best = b\n" +
           "    if c > best:\n        best = c\n    return best\n```\n\nСложность — O(1).";
}

static async Task<int> DownloadAsync(string name)
{
    var spec = WhisperModelManager.Find(name) ?? throw new ArgumentException("Неизвестная модель");
    if (WhisperModelManager.IsInstalled(spec))
    {
        Console.WriteLine($"already installed: {WhisperModelManager.GetPath(spec)}");
        return 0;
    }

    var last = -10;
    var progress = new Progress<ModelDownloadProgress>(p =>
    {
        if (p.TotalBytes is not > 0)
        {
            return;
        }

        var percent = (int)(p.BytesReceived * 100 / p.TotalBytes.Value);
        if (percent >= last + 10)
        {
            last = percent;
            Console.WriteLine($"{percent}%");
        }
    });

    await WhisperModelManager.DownloadAsync(spec, progress, CancellationToken.None);
    Console.WriteLine($"installed and SHA-1 verified: {WhisperModelManager.GetPath(spec)}");
    return 0;
}

static async Task<int> TranscribeAsync(string name, string wavPath, string language, string compute)
{
    var spec = WhisperModelManager.Find(name) ?? throw new ArgumentException("Неизвестная модель");
    var mode = language switch
    {
        "ru" => RecognitionLanguage.Russian,
        "en" => RecognitionLanguage.English,
        _ => RecognitionLanguage.Auto,
    };
    var preference = compute switch
    {
        "cpu" => ComputePreference.Cpu,
        "gpu" => ComputePreference.Gpu,
        _ => ComputePreference.Auto,
    };

    var samples = ReadWav(wavPath);
    var load = Stopwatch.StartNew();
    await using var transcriber = await WhisperTranscriber.LoadAsync(
        new WhisperEngineOptions(WhisperModelManager.GetPath(spec), mode, preference),
        CancellationToken.None);
    load.Stop();

    var run = Stopwatch.StartNew();
    var result = await transcriber.TranscribeAsync(new TranscriptionRequest(samples, null, false), CancellationToken.None);
    run.Stop();

    var seconds = samples.Length / 16000d;
    Console.WriteLine($"backend={transcriber.BackendName} load={load.ElapsedMilliseconds}ms audio={seconds:F1}s run={run.ElapsedMilliseconds}ms lang={result.Language}");
    Console.WriteLine(result.Text);
    return 0;
}

static float[] ReadWav(string path)
{
    using var reader = new BinaryReader(File.OpenRead(path));
    reader.ReadBytes(12);
    short channels = 0, bits = 0;
    int rate = 0;

    while (reader.BaseStream.Position < reader.BaseStream.Length)
    {
        var id = Encoding.ASCII.GetString(reader.ReadBytes(4));
        var size = reader.ReadInt32();
        if (id == "fmt ")
        {
            reader.ReadInt16();
            channels = reader.ReadInt16();
            rate = reader.ReadInt32();
            reader.ReadBytes(6);
            bits = reader.ReadInt16();
            reader.ReadBytes(size - 16);
        }
        else if (id == "data")
        {
            if (channels != 1 || bits != 16 || rate != 16000)
            {
                throw new InvalidDataException("Нужен WAV 16 кГц, моно, 16 бит.");
            }

            var bytes = reader.ReadBytes(size);
            var samples = new float[bytes.Length / 2];
            for (var i = 0; i < samples.Length; i++)
            {
                samples[i] = BitConverter.ToInt16(bytes, i * 2) / 32768f;
            }

            return samples;
        }
        else
        {
            reader.ReadBytes(size + (size & 1));
        }
    }

    throw new InvalidDataException("В файле нет аудиоданных.");
}
