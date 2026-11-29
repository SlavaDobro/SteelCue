using System.Text.Json;
using System.Text.Json.Serialization;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Speech;

namespace SteelCue.Core.Settings;

/// <summary>Настройки на диске. API-ключей здесь нет: они лежат в Windows Credential Manager.</summary>
public sealed class AppSettings
{
    public AudioSettings Audio { get; set; } = new();

    public SpeechSettings Speech { get; set; } = new();

    public LlmSettings Llm { get; set; } = new();

    public HintSettings Hints { get; set; } = new();

    public OverlaySettings Overlay { get; set; } = new();

    public HotkeySettings Hotkeys { get; set; } = new();
}

public sealed class AudioSettings
{
    /// <summary>null — системное устройство по умолчанию, с автопереключением.</summary>
    public string? OutputDeviceId { get; set; }

    public bool MicrophoneEnabled { get; set; }

    public string? MicrophoneDeviceId { get; set; }
}

public enum ComputePreference
{
    Auto,
    Gpu,
    Cpu,
}

public enum SpeechEngine
{
    /// <summary>Локальный Whisper распознаёт речь, выбранная ИИ-модель отвечает по тексту.</summary>
    LocalWhisper,

    /// <summary>Одна облачная модель OpenAI Realtime слушает звук и отвечает.</summary>
    OpenAiRealtime,
}

public sealed class SpeechSettings
{
    public SpeechEngine Engine { get; set; } = SpeechEngine.LocalWhisper;

    public string RealtimeModel { get; set; } = "gpt-realtime-2.1";

    /// <summary>Модель расшифровки для показа текста в окне (в режиме Realtime).</summary>
    public string RealtimeTranscriptionModel { get; set; } = "gpt-4o-mini-transcribe";

    /// <summary>Свой адрес WebSocket (прокси или совместимый сервер). Пусто — официальный OpenAI.</summary>
    public string? RealtimeEndpoint { get; set; }

    public string ModelName { get; set; } = "small";

    public RecognitionLanguage Language { get; set; } = RecognitionLanguage.Auto;

    public ComputePreference Compute { get; set; } = ComputePreference.Auto;

    public int EndSilenceMs { get; set; } = 600;

    public bool ShowInterim { get; set; } = true;
}

public sealed class LlmSettings
{
    public string ProviderId { get; set; } = "anthropic";

    /// <summary>Выбранная модель для каждого провайдера.</summary>
    public Dictionary<string, string> Models { get; set; } = [];

    public string? CustomEndpoint { get; set; }

    public int MaxOutputTokens { get; set; } = 2000;

    public int TimeoutSeconds { get; set; } = 45;

    /// <summary>Быстрый режим Claude (speed: fast): ответ генерируется быстрее, но стоит вдвое дороже.</summary>
    public bool ClaudeFastMode { get; set; }

    /// <summary>Глубина размышлений для моделей OpenAI и совместимых серверов. Низкая — быстрые подсказки.</summary>
    public Llm.ReasoningLevel Reasoning { get; set; } = Llm.ReasoningLevel.Low;
}

public sealed class HintSettings
{
    public bool AutoMode { get; set; } = true;

    public string? MeetingTopic { get; set; }

    public string? ReferenceText { get; set; }

    public string ProfileId { get; set; } = "general";

    public Hints.AnswerStyle AnswerStyle { get; set; } = Hints.AnswerStyle.Standard;

    public string? CustomInstruction { get; set; }

    public int ContextEntries { get; set; } = 40;

    public int ContextChars { get; set; } = 12_000;

    public double TurnMergeSeconds { get; set; } = 4;

    public double AutoSettleSeconds { get; set; } = 0.5;
}

public enum AppTheme
{
    Dark,
    Light,
}

public sealed class OverlaySettings
{
    public double? Left { get; set; }

    public double? Top { get; set; }

    public double Width { get; set; } = 460;

    public double Height { get; set; } = 620;

    public double FontSize { get; set; } = 14;

    public double Opacity { get; set; } = 0.96;

    public AppTheme Theme { get; set; } = AppTheme.Dark;

    /// <summary>Матовое стекло: размытие того, что под окном подсказок.</summary>
    public bool GlassBlur { get; set; } = true;

    /// <summary>Окна SteelCue по умолчанию исключены из захвата экрана.</summary>
    public bool ExcludeFromCapture { get; set; } = true;
}

public sealed class HotkeySettings
{
    public string Ask { get; set; } = "Ctrl+Alt+Q";

    public string StartStop { get; set; } = "Ctrl+Alt+S";

    public string Pause { get; set; } = "Ctrl+Alt+P";

    public string Cancel { get; set; } = "Ctrl+Alt+X";

    public string ClearContext { get; set; } = "Ctrl+Alt+K";

    public string ToggleAuto { get; set; } = "Ctrl+Alt+M";

    public string ToggleOverlay { get; set; } = "Ctrl+Alt+H";

    public string Screen { get; set; } = "Ctrl+Alt+B";

    public string CustomQuestion { get; set; } = "Ctrl+Alt+A";
}

public static class AppPaths
{
    public static string DataDirectory
    {
        get
        {
            var overrideDirectory = Environment.GetEnvironmentVariable("STEELCUE_DATA_DIR");
            return string.IsNullOrWhiteSpace(overrideDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SteelCue")
                : overrideDirectory;
        }
    }

    public static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");

    public static string ModelsDirectory
    {
        get
        {
            var overrideDirectory = Environment.GetEnvironmentVariable("STEELCUE_MODELS_DIR");
            return string.IsNullOrWhiteSpace(overrideDirectory)
                ? Path.Combine(DataDirectory, "models")
                : overrideDirectory;
        }
    }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        // Файл читает человек: кириллица остаётся кириллицей, а не \uXXXX.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;
    private readonly object _gate = new();

    public SettingsStore(string? path = null)
    {
        _path = path ?? AppPaths.SettingsFile;
    }

    public AppSettings Load()
    {
        lock (_gate)
        {
            try
            {
                if (File.Exists(_path))
                {
                    return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path), JsonOptions) ?? new AppSettings();
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                Diag.Error("Settings", "Файл настроек повреждён, используются значения по умолчанию.", ex);
                TryBackupCorruptFile();
            }

            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
                File.Move(temp, _path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Diag.Error("Settings", "Не удалось сохранить настройки.", ex);
            }
        }
    }

    private void TryBackupCorruptFile()
    {
        try
        {
            File.Move(_path, _path + ".corrupt", overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diag.Warn("Settings", "Не удалось сохранить копию повреждённых настроек.");
        }
    }
}

/// <summary>Хранилище секретов. Реализация — Windows Credential Manager.</summary>
public interface ISecretStore
{
    string? Get(string name);

    void Set(string name, string value);

    void Delete(string name);
}
