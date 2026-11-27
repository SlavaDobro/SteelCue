using SteelCue.Core.Audio;
using SteelCue.Core.Conversation;

namespace SteelCue.Core.Speech;

/// <summary>
/// Превращает звук в реплики. Две реализации: локальный Whisper
/// и облачная модель, которая сама слушает и отвечает (OpenAI Realtime).
/// </summary>
public interface ISpeechPipeline : IAsyncDisposable
{
    event Action<InterimTranscript>? InterimReceived;

    event Action<TranscriptEntry>? EntryAdded;

    event Action<bool>? RecognizingChanged;

    event Action<string>? TranscriptionFailed;

    event Action? RemoteSpeechStarted;

    bool IsRemoteSpeaking { get; }

    /// <summary>Сэмплы 16 кГц моно с потока захвата. Метод не должен блокировать.</summary>
    void Push(AudioSourceKind source, ReadOnlyMemory<float> samples);

    Task SetPausedAsync(bool paused);

    /// <summary>Дожидается расшифровки начатой реплики.</summary>
    Task FlushAsync(TimeSpan timeout);
}
