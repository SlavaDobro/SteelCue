namespace SteelCue.Core.Hints;

/// <summary>Как подавать ответ: содержание и правила не меняются, меняется только язык и объём.</summary>
public enum AnswerStyle
{
    Standard,
    Simple,
    Brief,
    Detailed,
}

public sealed record AnswerStyleInfo(AnswerStyle Style, string Name, string ShortName, string? Instruction)
{
    public override string ToString() => Name;
}

public static class AnswerStyles
{
    public static readonly IReadOnlyList<AnswerStyleInfo> All =
    [
        new(AnswerStyle.Standard, "Обычный", "Обычно", null),
        new(AnswerStyle.Simple, "Простыми словами", "Просто",
            "Пиши простыми разговорными словами, как живой человек объясняет коллеге. " +
            "Без канцелярита и умных терминов там, где можно сказать проще; если термин нужен, поясни его парой слов. " +
            "Короткие фразы, которые легко произнести вслух от первого лица."),
        new(AnswerStyle.Brief, "Коротко", "Кратко",
            "Отвечай как можно короче: не больше двух предложений и не больше трёх коротких тезисов, без вступлений и повторов."),
        new(AnswerStyle.Detailed, "Подробно", "Подробно",
            "После краткого ответа дай развёрнутое объяснение: почему так, пример и точные термины."),
    ];

    public static AnswerStyleInfo Get(AnswerStyle style) => All.FirstOrDefault(s => s.Style == style) ?? All[0];

    /// <summary>Следующий стиль по кругу — для переключателя в окне подсказок.</summary>
    public static AnswerStyle Next(AnswerStyle style)
    {
        var index = All.ToList().FindIndex(s => s.Style == style);
        return All[(index + 1) % All.Count].Style;
    }
}
