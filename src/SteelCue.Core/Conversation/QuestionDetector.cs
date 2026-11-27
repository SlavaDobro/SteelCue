namespace SteelCue.Core.Conversation;

/// <summary>Быстрая эвристика для автоматического режима. Работает локально, без обращения к модели.</summary>
public static class QuestionDetector
{
    private static readonly string[] Starters =
    [
        // Русский
        "как", "какой", "какая", "какое", "какие", "каким", "какую", "каких", "что", "чем", "чего", "чему",
        "почему", "зачем", "отчего", "когда", "где", "куда", "откуда", "кто", "кого", "кому", "сколько",
        "можете", "можешь", "могли", "сможете", "сможешь", "расскажите", "расскажи", "объясните", "объясни",
        "поясните", "поясни", "опишите", "опиши", "скажите", "скажи", "назовите", "назови", "приведите",
        "приведи", "покажите", "покажи", "уточните", "уточни", "есть", "правда", "верно",
        // English
        "what", "what's", "whats", "why", "how", "how's", "when", "where", "where's", "who", "who's", "whom",
        "which", "whose", "can", "could", "would", "will", "should", "shall", "do", "does", "did", "are",
        "is", "was", "were", "have", "has", "had", "tell", "explain", "describe", "walk", "give", "share",
    ];

    private static readonly HashSet<string> StarterSet = new(Starters, StringComparer.OrdinalIgnoreCase);

    // Слова-союзы: «что», «как» и подобные в начале фразы бывают и в утверждениях.
    private static readonly HashSet<string> WeakStarters = new(
        ["что", "как", "когда", "где", "есть", "правда", "верно", "is", "was", "have", "has", "had", "will", "do"],
        StringComparer.OrdinalIgnoreCase);

    public static bool LooksLikeQuestion(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();
        var wordCount = TranscriptFilter.WordCount(trimmed);
        if (trimmed.EndsWith('?') || trimmed.EndsWith("?\"", StringComparison.Ordinal))
        {
            return wordCount >= 2;
        }

        if (wordCount < 3)
        {
            return false;
        }

        var sentences = trimmed.Split(['.', '!', '?', '…'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var sentence in sentences.TakeLast(2))
        {
            if (SentenceLooksLikeQuestion(sentence))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SentenceLooksLikeQuestion(string sentence)
    {
        var words = sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 3)
        {
            return false;
        }

        var first = words[0].Trim(',', ':', ';', '"', '«', '»');
        if (!StarterSet.Contains(first))
        {
            return words.Any(w => w.Trim(',', ':', ';').Equals("ли", StringComparison.OrdinalIgnoreCase));
        }

        if (!WeakStarters.Contains(first))
        {
            return true;
        }

        // После слабого слова требуем признак вопроса, а не придаточное предложение.
        return words.Length <= 12 && !sentence.Contains(", что ", StringComparison.OrdinalIgnoreCase);
    }
}
