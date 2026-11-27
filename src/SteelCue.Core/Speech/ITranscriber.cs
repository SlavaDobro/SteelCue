namespace SteelCue.Core.Speech;

public enum RecognitionLanguage
{
    /// <summary>Автоопределение только между русским и английским.</summary>
    Auto,
    Russian,
    English,
}

public sealed record TranscriptionRequest(float[] Samples, string? Prompt, bool IsInterim);

public sealed record TranscriptionResult(string Text, string? Language);

/// <summary>Модуль распознавания. Реализация подключается отдельной сборкой.</summary>
public interface ITranscriber : IAsyncDisposable
{
    string BackendName { get; }

    Task<TranscriptionResult> TranscribeAsync(TranscriptionRequest request, CancellationToken cancellationToken);
}
