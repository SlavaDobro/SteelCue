namespace SteelCue.Core.Practice;

public enum MarkdownBlockKind
{
    Paragraph,
    Heading,
    Bullet,
    Code,
}

public sealed record MarkdownBlock(MarkdownBlockKind Kind, string Text, string? Language = null);

/// <summary>
/// Минимальный разбор Markdown для показа ответов модели: абзацы, заголовки, списки и блоки кода.
/// Незакрытый блок кода (ответ ещё приходит) тоже показывается как код.
/// </summary>
public static class MarkdownLite
{
    public static IReadOnlyList<MarkdownBlock> Parse(string? text)
    {
        var blocks = new List<MarkdownBlock>();
        if (string.IsNullOrEmpty(text))
        {
            return blocks;
        }

        var lines = text.Replace("\r\n", "\n").Split('\n');
        var paragraph = new List<string>();
        List<string>? code = null;
        string? language = null;

        void FlushParagraph()
        {
            if (paragraph.Count > 0)
            {
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Paragraph, string.Join(' ', paragraph)));
                paragraph.Clear();
            }
        }

        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (code is null)
                {
                    FlushParagraph();
                    code = [];
                    language = trimmed[3..].Trim();
                    language = language.Length == 0 ? null : language;
                }
                else
                {
                    blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, string.Join('\n', code), language));
                    code = null;
                    language = null;
                }

                continue;
            }

            if (code is not null)
            {
                code.Add(raw);
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            if (trimmed.StartsWith('#'))
            {
                FlushParagraph();
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Heading, trimmed.TrimStart('#').Trim()));
                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal)
                || trimmed.StartsWith("• ", StringComparison.Ordinal) || IsNumbered(trimmed))
            {
                FlushParagraph();
                var content = IsNumbered(trimmed) ? trimmed : trimmed[2..];
                blocks.Add(new MarkdownBlock(MarkdownBlockKind.Bullet, content.Trim()));
                continue;
            }

            paragraph.Add(trimmed);
        }

        FlushParagraph();
        if (code is not null)
        {
            blocks.Add(new MarkdownBlock(MarkdownBlockKind.Code, string.Join('\n', code), language));
        }

        return blocks;
    }

    /// <summary>Разбивает строку на куски: обычный текст, **жирный** и `код`.</summary>
    public static IReadOnlyList<(string Text, bool Bold, bool Code)> Inline(string text)
    {
        var result = new List<(string, bool, bool)>();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    result.Add((text[(i + 1)..end], false, true));
                    i = end + 1;
                    continue;
                }
            }

            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i)
                {
                    result.Add((text[(i + 2)..end], true, false));
                    i = end + 2;
                    continue;
                }
            }

            var next = text.IndexOfAny(['`', '*'], i + 1);
            if (next < 0)
            {
                next = text.Length;
            }

            result.Add((text[i..next], false, false));
            i = next;
        }

        return result;
    }

    private static bool IsNumbered(string line)
    {
        var dot = line.IndexOf(". ", StringComparison.Ordinal);
        return dot is > 0 and <= 3 && line[..dot].All(char.IsDigit);
    }
}
