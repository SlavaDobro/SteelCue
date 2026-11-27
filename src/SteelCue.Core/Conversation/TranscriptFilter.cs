using System.Globalization;
using System.Text;

namespace SteelCue.Core.Conversation;

/// <summary>Отсеивает типичные галлюцинации Whisper и повторы одного и того же фрагмента.</summary>
public static class TranscriptFilter
{
    private static readonly string[] HallucinationPhrases =
    [
        "субтитры сделал", "субтитры создавал", "субтитры подогнал", "субтитры делал", "редактор субтитров",
        "корректор", "продолжение следует", "спасибо за просмотр", "спасибо за внимание к видео",
        "подписывайтесь на канал", "подпишись на канал", "ставьте лайки",
        "thanks for watching", "thank you for watching", "please subscribe", "subscribe to my channel",
        "subtitles by", "transcribed by", "amara org",
    ];

    public static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        var depth = 0;
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '[':
                    depth++;
                    break;
                case ']' when depth > 0:
                    depth--;
                    break;
                case '♪' or '♫':
                    break;
                default:
                    if (depth == 0)
                    {
                        builder.Append(ch);
                    }

                    break;
            }
        }

        return string.Join(' ', builder.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    public static bool IsNoise(string cleanedText)
    {
        var normalized = Normalize(cleanedText);
        if (normalized.Length < 2)
        {
            return true;
        }

        if (cleanedText.StartsWith('(') && cleanedText.EndsWith(')'))
        {
            return true;
        }

        if (HallucinationPhrases.Any(normalized.Contains))
        {
            return true;
        }

        var words = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length >= 6)
        {
            var top = words.GroupBy(w => w).Max(g => g.Count());
            if (top >= words.Length * 0.7)
            {
                return true;
            }
        }

        return false;
    }

    public static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        var pendingSpace = false;
        foreach (var ch in text.Normalize(NormalizationForm.FormKC))
        {
            if (char.IsLetterOrDigit(ch))
            {
                if (pendingSpace && builder.Length > 0)
                {
                    builder.Append(' ');
                }

                pendingSpace = false;
                builder.Append(char.ToLower(ch, CultureInfo.InvariantCulture) == 'ё'
                    ? 'е'
                    : char.ToLower(ch, CultureInfo.InvariantCulture));
            }
            else
            {
                pendingSpace = true;
            }
        }

        return builder.ToString();
    }

    /// <summary>Коэффициент Жаккара по словам, 0..1.</summary>
    public static double Similarity(string left, string right)
    {
        var a = Normalize(left).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var b = Normalize(right).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        if (a.Count == 0 || b.Count == 0)
        {
            return 0;
        }

        var intersection = a.Count(b.Contains);
        return intersection / (double)(a.Count + b.Count - intersection);
    }

    public static int WordCount(string text) =>
        Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
}
