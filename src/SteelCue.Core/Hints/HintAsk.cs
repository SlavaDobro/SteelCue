using SteelCue.Core.Llm;

namespace SteelCue.Core.Hints;

public enum HintKind
{
    /// <summary>Подсказка, что ответить на последний вопрос собеседника.</summary>
    Answer,

    /// <summary>Уточняющие вопросы, которые пользователь может задать собеседнику.</summary>
    FollowUps,

    /// <summary>Краткий итог разговора.</summary>
    Recap,

    /// <summary>Собственный вопрос пользователя к модели.</summary>
    Custom,

    /// <summary>Анализ снимка экрана с учётом разговора.</summary>
    Screen,
}

/// <summary>Что именно пользователь попросил у модели.</summary>
public sealed record HintAsk(HintKind Kind, string? Question = null, LlmImage? Screenshot = null)
{
    public static readonly HintAsk Answer = new(HintKind.Answer);
}
