namespace SteelCue.Core.Audio;

public static class SpeechAudio
{
    /// <summary>Формат, который ожидает Whisper: 16 кГц, моно, float.</summary>
    public const int SampleRate = 16_000;
}

public enum AudioSourceKind
{
    System,
    Microphone,
}

public enum CaptureHealth
{
    Stopped,
    Running,
    /// <summary>Устройство пропало, идёт попытка переподключения.</summary>
    Reconnecting,
    Failed,
}

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault);

public sealed record CaptureOptions(
    string? OutputDeviceId,
    bool MicrophoneEnabled,
    string? MicrophoneDeviceId);

/// <summary>Источник звука. События приходят с фоновых потоков.</summary>
public interface IAudioCapture : IAsyncDisposable
{
    /// <summary>Сэмплы 16 кГц моно. Буфер действителен только на время обработчика.</summary>
    event Action<AudioSourceKind, ReadOnlyMemory<float>>? SamplesAvailable;

    /// <summary>Пиковый уровень 0..1.</summary>
    event Action<AudioSourceKind, float>? LevelChanged;

    event Action<AudioSourceKind, CaptureHealth, string?>? HealthChanged;

    Task StartAsync(CaptureOptions options, CancellationToken cancellationToken);

    Task StopAsync();
}

public interface IAudioDeviceCatalog
{
    IReadOnlyList<AudioDeviceInfo> GetOutputDevices();

    IReadOnlyList<AudioDeviceInfo> GetInputDevices();
}
