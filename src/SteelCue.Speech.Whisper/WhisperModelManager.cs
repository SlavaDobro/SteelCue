using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Settings;

namespace SteelCue.Speech.Whisper;

public sealed record WhisperModelSpec(string Name, string DisplayName, string SizeLabel, string Sha1)
{
    public string FileName => $"ggml-{Name}.bin";

    public override string ToString() => $"{DisplayName} ({SizeLabel})";
}

public sealed record ModelDownloadProgress(long BytesReceived, long? TotalBytes);

/// <summary>Скачивает модели whisper.cpp и проверяет их по опубликованным SHA-1.</summary>
public sealed class WhisperModelManager
{
    private const string BaseUrl = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/";

    // Контрольные суммы: github.com/ggml-org/whisper.cpp/blob/master/models/README.md
    public static readonly IReadOnlyList<WhisperModelSpec> Catalog =
    [
        new("tiny", "Tiny — самая быстрая", "75 МБ", "bd577a113a864445d4c299885e0cb97d4ba92b5f"),
        new("base", "Base — для слабых ПК", "142 МБ", "465707469ff3a37a2b9b8d8f89f2f99de7299dac"),
        new("small", "Small — баланс", "466 МБ", "55356645c2b361a969dfd0ef2c5a50d530afd8d5"),
        new("medium", "Medium — точнее, нужен GPU", "1,5 ГБ", "fd9727b6e1217c2f614f9b698455c4ffd82463b4"),
        new("large-v3-turbo", "Large v3 Turbo — лучшее качество, нужен GPU", "1,5 ГБ", "4af2b29d7ec73d781377bfd1758ca957a807e941"),
    ];

    private static readonly HttpClient Http = CreateClient();

    public static WhisperModelSpec? Find(string? name) =>
        Catalog.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));

    public static string GetPath(WhisperModelSpec spec) => Path.Combine(AppPaths.ModelsDirectory, spec.FileName);

    public static bool IsInstalled(WhisperModelSpec spec) => File.Exists(GetPath(spec));

    public static async Task DownloadAsync(
        WhisperModelSpec spec,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(AppPaths.ModelsDirectory);
        var target = GetPath(spec);
        var partial = target + ".part";

        var existing = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + spec.FileName);
        if (existing > 0)
        {
            request.Headers.Range = new RangeHeaderValue(existing, null);
        }

        using var response = await Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            File.Delete(partial);
            throw new IOException("Частично скачанный файл устарел. Повторите загрузку.");
        }

        response.EnsureSuccessStatusCode();

        var resuming = response.StatusCode == HttpStatusCode.PartialContent;
        if (!resuming)
        {
            existing = 0;
        }

        var total = response.Content.Headers.ContentLength + existing;

        await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (var file = new FileStream(
                         partial,
                         resuming ? FileMode.Append : FileMode.Create,
                         FileAccess.Write,
                         FileShare.None,
                         1 << 16,
                         useAsync: true))
        {
            var buffer = new byte[1 << 16];
            var received = existing;
            var lastReport = 0L;
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                received += read;
                if (received - lastReport >= 1 << 20)
                {
                    lastReport = received;
                    progress?.Report(new ModelDownloadProgress(received, total));
                }
            }

            progress?.Report(new ModelDownloadProgress(received, total));
        }

        var hash = await ComputeSha1Async(partial, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(hash, spec.Sha1, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(partial);
            Diag.Error("Whisper", $"Контрольная сумма модели {spec.Name} не совпала.");
            throw new InvalidDataException("Файл модели повреждён: контрольная сумма не совпала.");
        }

        File.Move(partial, target, overwrite: true);
        Diag.Info("Whisper", $"Модель {spec.Name} установлена.");
    }

    private static async Task<string> ComputeSha1Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
#pragma warning disable CA5350 // SHA-1 — формат контрольных сумм, опубликованный whisper.cpp.
        var hash = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
#pragma warning restore CA5350
        return Convert.ToHexStringLower(hash);
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(20),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SteelCue/1.0");
        return client;
    }
}
