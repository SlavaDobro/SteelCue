using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SteelCue.Core.Diagnostics;

/// <summary>
/// Диагностический журнал. В него пишутся только технические события:
/// ключи, аудио и текст разговоров сюда не передаются, а строки дополнительно очищаются.
/// </summary>
public static partial class Diag
{
    private const int RetentionDays = 7;
    private const int MaxMessageLength = 600;
    private static readonly object Gate = new();
    private static string? _directory;

    public static void Initialize(string directory)
    {
        lock (Gate)
        {
            Directory.CreateDirectory(directory);
            _directory = directory;
            DeleteOldLogs(directory);
        }
    }

    public static void Info(string area, string message) => Write("INFO", area, message, null);

    public static void Warn(string area, string message) => Write("WARN", area, message, null);

    public static void Error(string area, string message, Exception? exception = null) =>
        Write("ERROR", area, message, exception);

    /// <summary>Убирает из строки всё, похожее на секрет.</summary>
    public static string Redact(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var result = SecretPrefixRegex().Replace(value, "[redacted]");
        result = BearerRegex().Replace(result, "$1 [redacted]");
        result = KeyValueRegex().Replace(result, "$1=[redacted]");
        result = LongTokenRegex().Replace(result, "[redacted]");
        return result;
    }

    /// <summary>
    /// Для исключений пишем тип и стек. Текст сообщения сетевых SDK может содержать
    /// тело запроса или ответа, поэтому он в журнал не попадает.
    /// </summary>
    internal static string DescribeException(Exception exception)
    {
        var builder = new StringBuilder();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            builder.Append(current.GetType().FullName)
                .Append(" (HResult=0x")
                .Append(current.HResult.ToString("X8", CultureInfo.InvariantCulture))
                .Append(')');

            if (current.InnerException is not null)
            {
                builder.Append(" <- ");
            }
        }

        if (exception.StackTrace is { } stack)
        {
            builder.AppendLine().Append(stack);
        }

        return builder.ToString();
    }

    private static void Write(string level, string area, string message, Exception? exception)
    {
        string? directory;
        lock (Gate)
        {
            directory = _directory;
        }

        if (directory is null)
        {
            return;
        }

        var safe = Redact(message);
        if (safe.Length > MaxMessageLength)
        {
            safe = safe[..MaxMessageLength] + "…";
        }

        var now = DateTimeOffset.Now;
        var line = $"{now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {area}: {safe}";
        if (exception is not null)
        {
            line += Environment.NewLine + Redact(DescribeException(exception));
        }

        try
        {
            lock (Gate)
            {
                File.AppendAllText(
                    Path.Combine(directory, $"steelcue-{now:yyyyMMdd}.log"),
                    line + Environment.NewLine,
                    Encoding.UTF8);
            }
        }
        catch (IOException)
        {
            // Журнал не должен ронять приложение.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void DeleteOldLogs(string directory)
    {
        var threshold = DateTime.UtcNow.AddDays(-RetentionDays);
        foreach (var file in Directory.EnumerateFiles(directory, "steelcue-*.log"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < threshold)
                {
                    File.Delete(file);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [GeneratedRegex(@"\b(?:sk|pk|rk|xai|gsk|key)-[A-Za-z0-9_\-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex SecretPrefixRegex();

    [GeneratedRegex(@"\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=\-]+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"\b(api[_-]?key|x-api-key|authorization|token|secret|password)\s*[=:]\s*[""']?[^\s""',;]+", RegexOptions.IgnoreCase)]
    private static partial Regex KeyValueRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9_\-]{40,}\b")]
    private static partial Regex LongTokenRegex();
}
