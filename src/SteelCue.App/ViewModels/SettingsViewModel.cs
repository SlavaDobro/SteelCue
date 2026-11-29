using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteelCue.App.Interop;
using SteelCue.App.Services;
using SteelCue.Core.Audio;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Hints;
using SteelCue.Core.Llm;
using SteelCue.Core.Settings;
using SteelCue.Core.Speech;
using SteelCue.Speech.Whisper;

namespace SteelCue.App.ViewModels;

public sealed record Choice<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

public sealed partial class HotkeyRow : ObservableObject
{
    public HotkeyRow(HotkeyAction action, string label, string gesture)
    {
        Action = action;
        Label = label;
        _gesture = gesture;
    }

    public HotkeyAction Action { get; }

    public string Label { get; }

    [ObservableProperty]
    private string _gesture;

    [ObservableProperty]
    private string _problem = string.Empty;
}

public sealed partial class SettingsViewModel : ObservableObject
{
    public const int MaxReferenceChars = 60_000;

    private readonly AppServices _services;
    private readonly AppSettings _draft;
    private string _baseline = string.Empty;
    private CancellationTokenSource? _downloadCts;

    public SettingsViewModel(AppServices services)
    {
        _services = services;
        _draft = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(services.Settings))!;

        Providers = [.. services.Providers.All.Select(p => new Choice<string>(p.Id, p.DisplayName))];
        WhisperModels = [.. WhisperModelManager.Catalog];

        _micEnabled = _draft.Audio.MicrophoneEnabled;
        _endSilenceMs = _draft.Speech.EndSilenceMs;
        _showInterim = _draft.Speech.ShowInterim;
        _selectedLanguage = Languages.First(l => l.Value == _draft.Speech.Language);
        _selectedCompute = ComputeOptions.First(c => c.Value == _draft.Speech.Compute);
        _selectedWhisperModel = WhisperModelManager.Find(_draft.Speech.ModelName) ?? WhisperModels[2];
        _customEndpoint = _draft.Llm.CustomEndpoint ?? string.Empty;
        _maxOutputTokens = _draft.Llm.MaxOutputTokens;
        _timeoutSeconds = _draft.Llm.TimeoutSeconds;
        _claudeFastMode = _draft.Llm.ClaudeFastMode;
        _selectedReasoning = ReasoningLevels.First(r => r.Value == _draft.Llm.Reasoning);
        _autoMode = _draft.Hints.AutoMode;
        _meetingTopic = _draft.Hints.MeetingTopic ?? string.Empty;
        _referenceText = _draft.Hints.ReferenceText ?? string.Empty;
        _contextEntries = _draft.Hints.ContextEntries;
        _contextChars = _draft.Hints.ContextChars;
        _turnMergeSeconds = _draft.Hints.TurnMergeSeconds;
        _autoSettleSeconds = _draft.Hints.AutoSettleSeconds;
        _selectedEngine = Engines.First(e => e.Value == _draft.Speech.Engine);
        _realtimeModel = _draft.Speech.RealtimeModel;
        _realtimeTranscriptionModel = _draft.Speech.RealtimeTranscriptionModel;
        _realtimeEndpoint = _draft.Speech.RealtimeEndpoint ?? string.Empty;
        _selectedProfile = HintProfiles.Find(_draft.Hints.ProfileId);
        _selectedStyle = AnswerStyles.Get(_draft.Hints.AnswerStyle);
        _customInstruction = _draft.Hints.CustomInstruction ?? string.Empty;
        if (!RealtimeModels.Contains(_realtimeModel))
        {
            RealtimeModels.Insert(0, _realtimeModel);
        }

        var keys = _draft.Hotkeys;
        Hotkeys =
        [
            new(HotkeyAction.Ask, "Запросить подсказку", keys.Ask),
            new(HotkeyAction.StartStop, "Начать / остановить", keys.StartStop),
            new(HotkeyAction.Pause, "Пауза", keys.Pause),
            new(HotkeyAction.Cancel, "Отменить генерацию", keys.Cancel),
            new(HotkeyAction.ClearContext, "Очистить контекст", keys.ClearContext),
            new(HotkeyAction.ToggleAuto, "Авторежим вкл/выкл", keys.ToggleAuto),
            new(HotkeyAction.ToggleOverlay, "Показать / скрыть окно", keys.ToggleOverlay),
            new(HotkeyAction.Screen, "Анализ экрана", keys.Screen),
            new(HotkeyAction.CustomQuestion, "Свой вопрос", keys.CustomQuestion),
        ];

        RefreshDevices();
        _selectedProvider = Providers.FirstOrDefault(p => p.Value == _draft.Llm.ProviderId) ?? Providers[0];
        LoadProviderState();
        RefreshModelState();
        _baseline = Snapshot();
    }

    public event Action? CloseRequested;

    public event Action? FilesRequested;

    public event Action<AppSettings, IReadOnlyList<HotkeyRow>>? Saved;

    public ObservableCollection<Choice<string?>> OutputDevices { get; } = [];

    public ObservableCollection<Choice<string?>> InputDevices { get; } = [];

    public IReadOnlyList<Choice<string>> Providers { get; }

    public IReadOnlyList<WhisperModelSpec> WhisperModels { get; }

    public IReadOnlyList<Choice<RecognitionLanguage>> Languages { get; } =
    [
        new(RecognitionLanguage.Auto, "Авто (русский / английский)"),
        new(RecognitionLanguage.Russian, "Русский"),
        new(RecognitionLanguage.English, "English"),
    ];

    public IReadOnlyList<Choice<SpeechEngine>> Engines { get; } =
    [
        new(SpeechEngine.LocalWhisper, "Локальный Whisper + выбранная ИИ-модель"),
        new(SpeechEngine.OpenAiRealtime, "OpenAI Realtime: одна модель слушает и отвечает"),
    ];

    public IReadOnlyList<HintProfile> Profiles => HintProfiles.All;

    public IReadOnlyList<AnswerStyleInfo> Styles => AnswerStyles.All;

    public ObservableCollection<string> RealtimeModels { get; } = ["gpt-realtime-2.1", "gpt-realtime-2.1-mini"];

    public IReadOnlyList<string> TranscriptionModels { get; } = ["gpt-4o-mini-transcribe", "gpt-4o-transcribe", "gpt-transcribe"];

    public bool IsRealtime => SelectedEngine.Value == SpeechEngine.OpenAiRealtime;

    public bool IsWhisper => !IsRealtime;

    public IReadOnlyList<Choice<ComputePreference>> ComputeOptions { get; } =
    [
        new(ComputePreference.Auto, "Авто (GPU, если доступен)"),
        new(ComputePreference.Gpu, "GPU (Vulkan)"),
        new(ComputePreference.Cpu, "Только CPU"),
    ];

    public ObservableCollection<string> AvailableModels { get; } = [];

    public IReadOnlyList<HotkeyRow> Hotkeys { get; }

    public string LogsPath => AppPaths.LogsDirectory;

    public string ReferenceCounter => $"{ReferenceText.Length:N0} / {MaxReferenceChars:N0}";

    public bool IsCustomProvider => _services.Providers.Find(SelectedProvider.Value)?.Traits.RequiresEndpoint == true;

    [ObservableProperty]
    private Choice<string?>? _selectedOutput;

    [ObservableProperty]
    private Choice<string?>? _selectedInput;

    [ObservableProperty]
    private bool _micEnabled;

    [ObservableProperty]
    private WhisperModelSpec _selectedWhisperModel;

    [ObservableProperty]
    private Choice<RecognitionLanguage> _selectedLanguage;

    [ObservableProperty]
    private Choice<ComputePreference> _selectedCompute;

    [ObservableProperty]
    private int _endSilenceMs;

    [ObservableProperty]
    private bool _showInterim;

    [ObservableProperty]
    private string _modelStatus = string.Empty;

    [ObservableProperty]
    private bool _canDownloadModel;

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private double _downloadProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCustomProvider), nameof(ShowsReasoning))]
    private Choice<string> _selectedProvider;

    [ObservableProperty]
    private string _keyStatus = string.Empty;

    [ObservableProperty]
    private string _customEndpoint;

    [ObservableProperty]
    private string _selectedModel = string.Empty;

    [ObservableProperty]
    private string _modelsStatus = string.Empty;

    [ObservableProperty]
    private bool _isLoadingModels;

    [ObservableProperty]
    private int _maxOutputTokens;

    [ObservableProperty]
    private int _timeoutSeconds;

    [ObservableProperty]
    private bool _claudeFastMode;

    [ObservableProperty]
    private Choice<ReasoningLevel> _selectedReasoning;

    public IReadOnlyList<Choice<ReasoningLevel>> ReasoningLevels { get; } =
    [
        new(ReasoningLevel.Minimal, "Минимальная — быстрее всего"),
        new(ReasoningLevel.Low, "Низкая — быстро (рекомендуется)"),
        new(ReasoningLevel.Medium, "Средняя"),
        new(ReasoningLevel.High, "Высокая — для сложных задач, медленнее"),
        new(ReasoningLevel.Auto, "Как у модели по умолчанию"),
    ];

    public bool ShowsReasoning => SelectedProvider?.Value != "anthropic";

    [ObservableProperty]
    private bool _autoMode;

    [ObservableProperty]
    private string _meetingTopic;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReferenceCounter))]
    private string _referenceText;

    [ObservableProperty]
    private int _contextEntries;

    [ObservableProperty]
    private int _contextChars;

    [ObservableProperty]
    private double _turnMergeSeconds;

    [ObservableProperty]
    private double _autoSettleSeconds;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRealtime), nameof(IsWhisper))]
    private Choice<SpeechEngine> _selectedEngine;

    [ObservableProperty]
    private string _realtimeModel;

    [ObservableProperty]
    private string _realtimeTranscriptionModel;

    [ObservableProperty]
    private string _realtimeEndpoint;

    [ObservableProperty]
    private string _realtimeStatus = string.Empty;

    [ObservableProperty]
    private HintProfile _selectedProfile;

    [ObservableProperty]
    private AnswerStyleInfo _selectedStyle;

    [ObservableProperty]
    private string _customInstruction;

    [ObservableProperty]
    private string _referenceStatus = string.Empty;

    [ObservableProperty]
    private bool _isImporting;

    [ObservableProperty]
    private string _saveStatus = string.Empty;

    /// <summary>Ключ передаётся из PasswordBox напрямую и не хранится в свойствах модели.</summary>
    public void SaveKey(string key)
    {
        var trimmed = key.Trim();
        if (trimmed.Length == 0)
        {
            KeyStatus = "Введите ключ.";
            return;
        }

        try
        {
            _services.Secrets.Set(AppServices.SecretName(SelectedProvider.Value), trimmed);
            _services.Hints.ResetProviderBlocks();
            KeyStatus = "Ключ сохранён в Windows Credential Manager.";
            Diag.Info("Settings", $"Ключ сохранён: {SelectedProvider.Value}.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or ArgumentException)
        {
            Diag.Error("Settings", "Не удалось сохранить ключ.", ex);
            KeyStatus = "Не удалось сохранить ключ.";
        }
    }

    public void CancelDownload() => _downloadCts?.Cancel();

    [RelayCommand]
    private void DeleteKey()
    {
        try
        {
            _services.Secrets.Delete(AppServices.SecretName(SelectedProvider.Value));
            KeyStatus = "Ключ удалён.";
            Diag.Info("Settings", $"Ключ удалён: {SelectedProvider.Value}.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Diag.Error("Settings", "Не удалось удалить ключ.", ex);
            KeyStatus = "Не удалось удалить ключ.";
        }
    }

    [RelayCommand]
    private async Task LoadModelsAsync()
    {
        var provider = _services.Providers.Find(SelectedProvider.Value);
        if (provider is null)
        {
            return;
        }

        IsLoadingModels = true;
        ModelsStatus = "Загружаю список…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var connection = _services.BuildConnection(provider, CustomEndpoint);
            var models = await provider.ListModelsAsync(connection, cts.Token);

            var current = SelectedModel;
            AvailableModels.Clear();
            foreach (var model in models)
            {
                AvailableModels.Add(model.Id);
            }

            SelectedModel = current;
            ModelsStatus = models.Count == 0 ? "Сервер не вернул моделей." : $"Подключение работает, моделей: {models.Count}.";
        }
        catch (LlmException ex)
        {
            ModelsStatus = ex.Message;
        }
        catch (OperationCanceledException)
        {
            ModelsStatus = "Сервер не ответил вовремя.";
        }
        finally
        {
            IsLoadingModels = false;
        }
    }

    /// <summary>Список Realtime-моделей, доступных ключу OpenAI.</summary>
    [RelayCommand]
    private async Task LoadRealtimeModelsAsync()
    {
        var provider = _services.Providers.Find("openai");
        if (provider is null)
        {
            return;
        }

        RealtimeStatus = "Загружаю список…";
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var models = await provider.ListModelsAsync(_services.BuildConnection(provider), cts.Token);
            var realtime = models.Select(m => m.Id).Where(id => id.Contains("realtime", StringComparison.OrdinalIgnoreCase)).ToList();

            var current = RealtimeModel;
            RealtimeModels.Clear();
            foreach (var id in realtime)
            {
                RealtimeModels.Add(id);
            }

            RealtimeModel = current;
            RealtimeStatus = realtime.Count == 0
                ? "Ключ OpenAI работает, но Realtime-модели ему недоступны."
                : $"Ключ OpenAI работает, Realtime-моделей: {realtime.Count}.";
        }
        catch (LlmException ex)
        {
            RealtimeStatus = ex.Message;
        }
        catch (OperationCanceledException)
        {
            RealtimeStatus = "Сервер не ответил вовремя.";
        }
    }

    [RelayCommand]
    private void AddFiles() => FilesRequested?.Invoke();

    [RelayCommand]
    private void ClearReference()
    {
        ReferenceText = string.Empty;
        ReferenceStatus = "Справка очищена. Нажмите «Сохранить».";
    }

    /// <summary>Добавляет текст файлов в справку. Ничего не обрезается молча: обо всём сообщается.</summary>
    public async Task ImportFilesAsync(IReadOnlyList<string> paths)
    {
        IsImporting = true;
        ReferenceStatus = "Читаю файлы…";
        var builder = new System.Text.StringBuilder(ReferenceText.TrimEnd());
        var added = 0;
        var problems = new List<string>();
        const string marker = "\n[…дальше файл не поместился в лимит справки]\n";

        foreach (var path in paths)
        {
            var name = Path.GetFileName(path);
            string text;
            try
            {
                text = await Task.Run(() => DocumentImporter.ReadText(path));
            }
            catch (DocumentImportException ex)
            {
                problems.Add($"{name}: {ex.Message}");
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{name}: не удалось открыть файл (он занят или нет доступа)");
                continue;
            }

            var block = (builder.Length > 0 ? "\n\n" : string.Empty) + $"=== Файл: {name} ===\n{text}";
            var room = MaxReferenceChars - builder.Length;
            if (room < 300)
            {
                problems.Add($"{name}: не поместился, справка уже заполнена");
                continue;
            }

            if (block.Length > room)
            {
                block = block[..(room - marker.Length)] + marker;
                problems.Add($"{name}: добавлен частично, длиннее оставшегося места ({room:N0} символов)");
            }

            builder.Append(block);
            added++;
        }

        ReferenceText = builder.ToString();
        IsImporting = false;
        ReferenceStatus = (added > 0 ? $"Добавлено файлов: {added}. Нажмите «Сохранить». " : string.Empty)
                          + string.Join("; ", problems);
        Diag.Info("Settings", $"Импорт файлов: добавлено {added}, проблем {problems.Count}.");
    }

    [RelayCommand]
    private void RefreshDevices()
    {
        var output = SelectedOutput?.Value ?? _draft.Audio.OutputDeviceId;
        var input = SelectedInput?.Value ?? _draft.Audio.MicrophoneDeviceId;

        Fill(OutputDevices, _services.Devices.GetOutputDevices());
        Fill(InputDevices, _services.Devices.GetInputDevices());

        SelectedOutput = OutputDevices.FirstOrDefault(d => d.Value == output) ?? OutputDevices[0];
        SelectedInput = InputDevices.FirstOrDefault(d => d.Value == input) ?? InputDevices[0];
    }

    [RelayCommand]
    private async Task DownloadModelAsync()
    {
        var spec = SelectedWhisperModel;
        _downloadCts = new CancellationTokenSource();
        IsDownloading = true;
        CanDownloadModel = false;
        DownloadProgress = 0;
        ModelStatus = $"Скачиваю {spec.FileName}…";

        var progress = new Progress<ModelDownloadProgress>(p =>
        {
            if (p.TotalBytes is > 0)
            {
                DownloadProgress = p.BytesReceived * 100d / p.TotalBytes.Value;
                ModelStatus = $"Скачано {p.BytesReceived / 1048576:N0} из {p.TotalBytes.Value / 1048576:N0} МБ";
            }
        });

        try
        {
            await WhisperModelManager.DownloadAsync(spec, progress, _downloadCts.Token);
            RefreshModelState();
        }
        catch (OperationCanceledException)
        {
            ModelStatus = "Загрузка приостановлена. Её можно продолжить.";
            CanDownloadModel = true;
        }
        catch (InvalidDataException ex)
        {
            ModelStatus = ex.Message;
            CanDownloadModel = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            Diag.Error("Whisper", "Ошибка загрузки модели.", ex);
            ModelStatus = "Не удалось скачать модель. Проверьте интернет и место на диске.";
            CanDownloadModel = true;
        }
        finally
        {
            IsDownloading = false;
            _downloadCts.Dispose();
            _downloadCts = null;
        }
    }

    [RelayCommand]
    private void StopDownload() => CancelDownload();

    [RelayCommand]
    private void OpenLogs()
    {
        Directory.CreateDirectory(AppPaths.LogsDirectory);
        Process.Start(new ProcessStartInfo(AppPaths.LogsDirectory) { UseShellExecute = true });
    }

    [RelayCommand]
    private void Save()
    {
        if (ReferenceText.Length > MaxReferenceChars)
        {
            SaveStatus = $"Справочный текст длиннее {MaxReferenceChars:N0} символов.";
            return;
        }

        ApplyToDraft();

        // Настройки окна могли измениться в оверлее, пока открыт этот диалог.
        _draft.Overlay = _services.Settings.Overlay;

        var snapshot = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(_draft))!;
        snapshot.Overlay = _services.Settings.Overlay;
        Saved?.Invoke(snapshot, Hotkeys);
        _baseline = Snapshot();

        SaveStatus = Hotkeys.Any(h => h.Problem.Length > 0)
            ? "Сохранено, но часть горячих клавиш не назначена."
            : _services.Session.State == SessionState.Stopped
                ? "Сохранено."
                : "Сохранено. Звук и распознавание применятся при следующем запуске.";
    }

    /// <summary>Есть ли изменения, которые ещё не сохранены кнопкой «Сохранить».</summary>
    public bool HasUnsavedChanges() => Snapshot() != _baseline;

    private string Snapshot()
    {
        ApplyToDraft();
        var overlay = _draft.Overlay;
        _draft.Overlay = null!;
        try
        {
            return JsonSerializer.Serialize(_draft);
        }
        finally
        {
            _draft.Overlay = overlay;
        }
    }

    private void ApplyToDraft()
    {
        _draft.Audio.OutputDeviceId = SelectedOutput?.Value;
        _draft.Audio.MicrophoneEnabled = MicEnabled;
        _draft.Audio.MicrophoneDeviceId = SelectedInput?.Value;

        _draft.Speech.ModelName = SelectedWhisperModel.Name;
        _draft.Speech.Language = SelectedLanguage.Value;
        _draft.Speech.Compute = SelectedCompute.Value;
        _draft.Speech.EndSilenceMs = Math.Clamp(EndSilenceMs, 200, 3000);
        _draft.Speech.ShowInterim = ShowInterim;

        StoreSelectedModel();
        _draft.Llm.ProviderId = SelectedProvider.Value;
        _draft.Llm.CustomEndpoint = string.IsNullOrWhiteSpace(CustomEndpoint) ? null : CustomEndpoint.Trim();
        _draft.Llm.MaxOutputTokens = Math.Clamp(MaxOutputTokens, 128, 16_000);
        _draft.Llm.TimeoutSeconds = Math.Clamp(TimeoutSeconds, 5, 300);
        _draft.Llm.ClaudeFastMode = ClaudeFastMode;
        _draft.Llm.Reasoning = SelectedReasoning.Value;

        _draft.Hints.AutoMode = AutoMode;
        _draft.Hints.MeetingTopic = string.IsNullOrWhiteSpace(MeetingTopic) ? null : MeetingTopic.Trim();
        _draft.Hints.ReferenceText = string.IsNullOrWhiteSpace(ReferenceText) ? null : ReferenceText;
        _draft.Hints.ContextEntries = Math.Clamp(ContextEntries, 2, 200);
        _draft.Hints.ContextChars = Math.Clamp(ContextChars, 500, 100_000);
        _draft.Hints.TurnMergeSeconds = Math.Clamp(TurnMergeSeconds, 0.5, 30);
        _draft.Hints.AutoSettleSeconds = Math.Clamp(AutoSettleSeconds, 0.2, 10);
        _draft.Hints.ProfileId = SelectedProfile.Id;
        _draft.Hints.AnswerStyle = SelectedStyle.Style;
        _draft.Hints.CustomInstruction = string.IsNullOrWhiteSpace(CustomInstruction) ? null : CustomInstruction.Trim();

        _draft.Speech.Engine = SelectedEngine.Value;
        _draft.Speech.RealtimeModel = string.IsNullOrWhiteSpace(RealtimeModel) ? "gpt-realtime-2.1" : RealtimeModel.Trim();
        _draft.Speech.RealtimeTranscriptionModel = string.IsNullOrWhiteSpace(RealtimeTranscriptionModel)
            ? "gpt-4o-mini-transcribe"
            : RealtimeTranscriptionModel.Trim();
        _draft.Speech.RealtimeEndpoint = string.IsNullOrWhiteSpace(RealtimeEndpoint) ? null : RealtimeEndpoint.Trim();

        var keys = _draft.Hotkeys;
        keys.Ask = GestureOf(HotkeyAction.Ask);
        keys.StartStop = GestureOf(HotkeyAction.StartStop);
        keys.Pause = GestureOf(HotkeyAction.Pause);
        keys.Cancel = GestureOf(HotkeyAction.Cancel);
        keys.ClearContext = GestureOf(HotkeyAction.ClearContext);
        keys.ToggleAuto = GestureOf(HotkeyAction.ToggleAuto);
        keys.ToggleOverlay = GestureOf(HotkeyAction.ToggleOverlay);
        keys.Screen = GestureOf(HotkeyAction.Screen);
        keys.CustomQuestion = GestureOf(HotkeyAction.CustomQuestion);

    }

    private static readonly Dictionary<string, (string Endpoint, string? Model, string Hint)> Presets = new()
    {
        ["anthropic"] = (string.Empty, null,
            "Claude: вставьте ключ sk-ant-… с platform.claude.com, нажмите «Сохранить ключ», затем «Проверить и загрузить список»."),
        ["openai"] = (string.Empty, null,
            "OpenAI: вставьте ключ с platform.openai.com/api-keys, нажмите «Сохранить ключ», затем «Проверить и загрузить список»."),
        ["proxyapi"] = ("https://api.proxyapi.ru/v1", "openai/gpt-6.2-sol",
            "ProxyAPI: вставьте ключ из личного кабинета. Модели пишутся с приставкой: openai/gpt-6.2-sol, openai/gpt-6.1-terra."),
        ["openrouter"] = ("https://openrouter.ai/api/v1", null,
            "OpenRouter: вставьте ключ с openrouter.ai и нажмите «Проверить и загрузить список»."),
        ["ollama"] = ("http://localhost:11434/v1", null,
            "Ollama: ключ не нужен. Скачайте модель командой ollama pull qwen3.5:9b и загрузите список."),
        ["lmstudio"] = ("http://localhost:1234/v1", null,
            "LM Studio: включите сервер во вкладке Developer, ключ не нужен. Затем загрузите список."),
    };

    /// <summary>Готовые адреса популярных сервисов: не нужно искать их в документации.</summary>
    [RelayCommand]
    private void ApplyPreset(string name)
    {
        if (!Presets.TryGetValue(name, out var preset))
        {
            return;
        }

        var providerId = name is "anthropic" or "openai" ? name : "custom";
        var provider = Providers.FirstOrDefault(p => p.Value == providerId);
        if (provider is not null && SelectedProvider != provider)
        {
            SelectedProvider = provider;
        }

        if (providerId == "custom")
        {
            CustomEndpoint = preset.Endpoint;
        }

        if (preset.Model is not null && (string.IsNullOrWhiteSpace(SelectedModel) || !SelectedModel.Contains('/')))
        {
            SelectedModel = preset.Model;
        }

        PresetHint = preset.Hint;
    }

    [ObservableProperty]
    private string _presetHint = string.Empty;

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    partial void OnSelectedWhisperModelChanged(WhisperModelSpec value) => RefreshModelState();

    partial void OnSelectedProviderChanging(Choice<string> value) => StoreSelectedModel();

    partial void OnSelectedProviderChanged(Choice<string> value) => LoadProviderState();

    private void StoreSelectedModel()
    {
        if (SelectedProvider is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(SelectedModel))
        {
            _draft.Llm.Models.Remove(SelectedProvider.Value);
        }
        else
        {
            _draft.Llm.Models[SelectedProvider.Value] = SelectedModel.Trim();
        }
    }

    private void LoadProviderState()
    {
        var provider = _services.Providers.Find(SelectedProvider.Value);
        AvailableModels.Clear();
        ModelsStatus = string.Empty;

        if (provider is null)
        {
            return;
        }

        var model = _draft.Llm.Models.GetValueOrDefault(provider.Id) ?? provider.SuggestedModel ?? string.Empty;
        if (model.Length > 0)
        {
            AvailableModels.Add(model);
        }

        SelectedModel = model;

        try
        {
            var hasKey = _services.Secrets.Get(AppServices.SecretName(provider.Id)) is not null;
            KeyStatus = hasKey
                ? "Ключ сохранён в Windows Credential Manager."
                : provider.Traits.RequiresApiKey ? "Ключ не задан." : "Ключ не задан (для локальных серверов не нужен).";
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Diag.Error("Settings", "Не удалось прочитать ключ.", ex);
            KeyStatus = "Не удалось проверить ключ.";
        }
    }

    private void RefreshModelState()
    {
        var spec = SelectedWhisperModel;
        var installed = WhisperModelManager.IsInstalled(spec);
        CanDownloadModel = !installed && !IsDownloading;
        if (!IsDownloading)
        {
            DownloadProgress = installed ? 100 : 0;
            ModelStatus = installed
                ? "Модель установлена."
                : $"Модель не установлена. Будет скачан файл {spec.FileName} ({spec.SizeLabel}) с huggingface.co.";
        }
    }

    private string GestureOf(HotkeyAction action) => Hotkeys.First(h => h.Action == action).Gesture;

    private static void Fill(ObservableCollection<Choice<string?>> target, IReadOnlyList<AudioDeviceInfo> devices)
    {
        target.Clear();
        var defaultDevice = devices.FirstOrDefault(d => d.IsDefault);
        target.Add(new Choice<string?>(null, defaultDevice is null
            ? "Системное по умолчанию"
            : $"Системное по умолчанию ({defaultDevice.Name})"));

        foreach (var device in devices)
        {
            target.Add(new Choice<string?>(device.Id, device.Name));
        }
    }
}
