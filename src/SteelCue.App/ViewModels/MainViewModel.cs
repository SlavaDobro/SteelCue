using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SteelCue.App.Interop;
using SteelCue.App.Services;
using SteelCue.Core.Audio;
using SteelCue.Core.Conversation;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Hints;
using SteelCue.Core.Llm;
using SteelCue.Core.Settings;
using SteelCue.Core.Speech;

namespace SteelCue.App.ViewModels;

public enum ActivityKind
{
    Stopped,
    Loading,
    Paused,
    Listening,
    Recognizing,
    Generating,
    Error,
}

public sealed partial class TranscriptLine : ObservableObject
{
    public TranscriptLine(Speaker speaker, string text, bool isInterim)
    {
        Speaker = speaker;
        _text = text;
        _isInterim = isInterim;
    }

    public Speaker Speaker { get; }

    public string SpeakerLabel => Speaker == Speaker.Me ? "Я" : "Собеседник";

    public bool IsMe => Speaker == Speaker.Me;

    [ObservableProperty]
    private string _text;

    [ObservableProperty]
    private bool _isInterim;
}

public sealed partial class MainViewModel : ObservableObject
{
    private const int MaxVisibleLines = 200;
    private static readonly TimeSpan ManualFlushTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan NoticeLifetime = TimeSpan.FromSeconds(6);

    private readonly AppServices _services;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _noticeTimer;
    private readonly StringBuilder _pendingAnswer = new();
    private readonly object _answerGate = new();
    private readonly Dictionary<Speaker, TranscriptLine> _interimLines = [];

    private float _systemLevelRaw;
    private float _micLevelRaw;
    private long _activeRunId;
    private bool _answerDirty;
    private bool _recognizing;
    private bool _generating;
    private bool _asking;
    private bool _syncingExclusion;
    private string? _captureError;
    private string? _sessionError;
    private string? _hintError;
    private SessionState _sessionState = SessionState.Stopped;

    public MainViewModel(AppServices services, Dispatcher dispatcher)
    {
        _services = services;
        _dispatcher = dispatcher;

        var overlay = services.Settings.Overlay;
        _fontSizeValue = overlay.FontSize;
        _windowOpacity = overlay.Opacity;
        _isDarkTheme = overlay.Theme == AppTheme.Dark;
        _isAutoMode = services.Settings.Hints.AutoMode;
        _excludeFromCapture = overlay.ExcludeFromCapture;
        _glassBlur = overlay.GlassBlur;
        _answerHeader = BuildAnswerHeader();

        _uiTimer = new DispatcherTimer(DispatcherPriority.Render, dispatcher) { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += (_, _) => FlushUi();
        _uiTimer.Start();

        _noticeTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = NoticeLifetime };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            Notice = string.Empty;
        };

        var session = services.Session;
        session.StateChanged += state => Post(() => OnSessionState(state));
        session.LevelChanged += OnLevel;
        session.HealthChanged += (source, health, message) => Post(() => OnHealth(source, health, message));
        session.InterimReceived += interim => Post(() => OnInterim(interim));
        session.EntryAdded += entry =>
        {
            services.Hints.NotifyEntry(entry);
            Post(() => OnEntry(entry));
        };
        session.RecognizingChanged += value => Post(() =>
        {
            _recognizing = value;
            RefreshStatus();
        });
        session.SpeechError += message => Post(() => ShowNotice(message));
        session.SessionError += message => Post(() =>
        {
            _sessionError = message;
            RefreshStatus();
        });

        var hints = services.Hints;
        hints.Started += started => Post(() => OnHintStarted(started));
        hints.Delta += OnHintDelta;
        hints.Finished += finished => Post(() => OnHintFinished(finished));
        hints.Failed += failed => Post(() => OnHintFailed(failed));
        hints.Cancelled += runId => Post(() => OnHintCancelled(runId));
        hints.AutoSkipped += outcome => Post(() =>
        {
            if (outcome == HintRequestOutcome.AutoBlocked)
            {
                ShowNotice("Автоподсказки приостановлены из-за ошибки провайдера.");
            }
        });

        RefreshStatus();
    }

    public event Action? TranscriptChanged;

    public event Action? SettingsRequested;

    public event Action? ExclusionChanged;

    public event Action? ThemeChanged;

    public event Action? GlassChanged;

    public event Action? MinimizeRequested;

    public event Action? CloseRequested;

    public event Action? CustomQuestionRequested;

    public ObservableCollection<TranscriptLine> Lines { get; } = [];

    [ObservableProperty]
    private string _statusText = "Остановлено";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPulsing))]
    private ActivityKind _activity = ActivityKind.Stopped;

    [ObservableProperty]
    private bool _glassBlur;

    /// <summary>Точка статуса «дышит», пока программа слушает, распознаёт или думает.</summary>
    public bool IsPulsing => Activity is ActivityKind.Listening or ActivityKind.Recognizing or ActivityKind.Generating;

    [ObservableProperty]
    private double _systemLevel;

    [ObservableProperty]
    private double _micLevel;

    [ObservableProperty]
    private bool _isMicActive;

    [ObservableProperty]
    private string _answerText = string.Empty;

    [ObservableProperty]
    private string _answerHeader;

    [ObservableProperty]
    private string _questionText = string.Empty;

    [ObservableProperty]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private string _notice = string.Empty;

    [ObservableProperty]
    private double _fontSizeValue;

    [ObservableProperty]
    private double _windowOpacity;

    [ObservableProperty]
    private bool _isDarkTheme;

    [ObservableProperty]
    private bool _isAutoMode;

    [ObservableProperty]
    private bool _excludeFromCapture;

    [ObservableProperty]
    private string _exclusionStatus = "Окно видно при демонстрации экрана";

    [ObservableProperty]
    private CaptureExclusionState _exclusionState = CaptureExclusionState.Off;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(CanPause), nameof(CanStop), nameof(PauseGlyph), nameof(PauseTip))]
    private bool _isRunning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPause), nameof(PauseGlyph), nameof(PauseTip))]
    private bool _isPaused;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStart), nameof(CanPause), nameof(CanStop))]
    private bool _isTransitioning;

    [ObservableProperty]
    private bool _isGenerating;

    public bool CanStart => !IsRunning && !IsTransitioning;

    public bool CanPause => IsRunning && !IsTransitioning;

    public bool CanStop => IsRunning || _sessionState == SessionState.Loading;

    public string PauseGlyph => IsPaused ? "" : "";

    public string PauseTip => IsPaused ? "Продолжить" : "Пауза";

    public void HandleHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.Ask:
                _ = AskAsync();
                break;
            case HotkeyAction.StartStop:
                _ = IsRunning || _sessionState == SessionState.Loading ? StopAsync() : StartAsync();
                break;
            case HotkeyAction.Pause:
                _ = PauseAsync();
                break;
            case HotkeyAction.Cancel:
                CancelGeneration();
                break;
            case HotkeyAction.ClearContext:
                ClearContext();
                break;
            case HotkeyAction.Screen:
                _ = AnalyzeScreenAsync();
                break;
            case HotkeyAction.ToggleAuto:
                IsAutoMode = !IsAutoMode;
                ShowNotice(IsAutoMode ? "Автоматический режим включён" : "Ручной режим");
                break;
        }
    }

    public void SetExclusionResult(CaptureExclusionResult result)
    {
        ExclusionState = result.State;
        ExclusionStatus = result.Message;
        if (result.State is CaptureExclusionState.Failed or CaptureExclusionState.Unsupported)
        {
            ShowNotice(result.Message);

            // Переключатель не должен показывать защиту, которая не включилась.
            if (ExcludeFromCapture)
            {
                // Только сбрасываем переключатель, не вызывая Windows повторно.
                _syncingExclusion = true;
                try
                {
                    ExcludeFromCapture = false;
                }
                finally
                {
                    _syncingExclusion = false;
                }
            }
        }
    }

    public void ReloadFromSettings()
    {
        var settings = _services.Settings;
        AnswerHeader = BuildAnswerHeader();
        FontSizeValue = settings.Overlay.FontSize;
        WindowOpacity = settings.Overlay.Opacity;
        IsDarkTheme = settings.Overlay.Theme == AppTheme.Dark;
        IsAutoMode = settings.Hints.AutoMode;
        ExcludeFromCapture = settings.Overlay.ExcludeFromCapture;
        GlassBlur = settings.Overlay.GlassBlur;
        _hintError = null;
        RefreshStatus();
    }

    public void ShowNotice(string message)
    {
        Notice = message;
        _noticeTimer.Stop();
        _noticeTimer.Start();
    }

    /// <summary>Сообщение, которое не исчезает само: например, о занятой горячей клавише.</summary>
    public void ShowPersistentNotice(string message)
    {
        _noticeTimer.Stop();
        Notice = message;
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        _sessionError = null;
        _captureError = null;
        RefreshStatus();
        await _services.Session.StartAsync();
    }

    [RelayCommand]
    private Task PauseAsync() => _services.Session.TogglePauseAsync();

    [RelayCommand]
    private async Task StopAsync()
    {
        await _services.Session.StopAsync();
        _captureError = null;
        RefreshStatus();
    }

    [RelayCommand]
    private async Task AskAsync()
    {
        if (_asking)
        {
            return;
        }

        _asking = true;
        _hintError = null;
        RefreshStatus();
        try
        {
            await _services.Session.FlushAsync(ManualFlushTimeout);
            var outcome = _services.Hints.RequestManual();
            switch (outcome)
            {
                case HintRequestOutcome.NoQuestion:
                    ShowNotice("Пока нет реплик для ответа.");
                    break;
                case HintRequestOutcome.AlreadyAnswered:
                    ShowNotice("На этот вопрос уже есть ответ. «Повторить» запросит новый.");
                    break;
            }
        }
        finally
        {
            _asking = false;
        }
    }

    [RelayCommand]
    private Task FollowUpsAsync() => SubmitActionAsync(new HintAsk(HintKind.FollowUps));

    [RelayCommand]
    private Task RecapAsync() => SubmitActionAsync(new HintAsk(HintKind.Recap));

    [RelayCommand]
    private Task AnalyzeScreenAsync()
    {
        var screenshot = TryCaptureScreen();
        return screenshot is null ? Task.CompletedTask : SubmitActionAsync(new HintAsk(HintKind.Screen, null, screenshot));
    }

    [RelayCommand]
    private void AskOwn() => CustomQuestionRequested?.Invoke();

    /// <summary>Свой вопрос пользователя, при желании со снимком экрана.</summary>
    public Task SubmitCustomAsync(string question, LlmImage? screenshot) =>
        SubmitActionAsync(screenshot is null
            ? new HintAsk(HintKind.Custom, question)
            : new HintAsk(HintKind.Screen, string.IsNullOrWhiteSpace(question) ? null : question, screenshot));

    public LlmImage? TryCaptureScreen()
    {
        try
        {
            var screenshot = ScreenCapture.CaptureActiveMonitor();
            Diag.Info("Hints", $"Снимок экрана {screenshot.Width}x{screenshot.Height}, {screenshot.Data.Length / 1024} КБ.");
            return screenshot;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or OutOfMemoryException)
        {
            Diag.Error("Hints", "Не удалось сделать снимок экрана.", ex);
            ShowNotice("Не удалось сделать снимок экрана.");
            return null;
        }
    }

    private async Task SubmitActionAsync(HintAsk ask)
    {
        _hintError = null;
        RefreshStatus();

        // Дописываем начатую реплику, чтобы она попала в контекст.
        await _services.Session.FlushAsync(TimeSpan.FromSeconds(3));
        if (_services.Hints.RequestAction(ask) == HintRequestOutcome.NoQuestion)
        {
            ShowNotice(ask.Kind is HintKind.FollowUps or HintKind.Recap
                ? "Пока нет реплик: сначала нужен разговор."
                : "Введите вопрос.");
        }
    }

    [RelayCommand]
    private void Regenerate()
    {
        _hintError = null;
        if (_services.Hints.RequestManual(force: true) == HintRequestOutcome.NoQuestion)
        {
            ShowNotice("Пока нет реплик для ответа.");
        }
    }

    [RelayCommand]
    private void CancelGeneration() => _services.Hints.CancelCurrent();

    [RelayCommand]
    private void ClearContext()
    {
        _services.Conversation.Clear();
        _interimLines.Clear();
        Lines.Clear();
        lock (_answerGate)
        {
            _pendingAnswer.Clear();
            _answerDirty = false;
            _activeRunId = 0;
        }

        AnswerText = string.Empty;
        QuestionText = string.Empty;
        _hintError = null;
        RefreshStatus();
        ShowNotice("Контекст очищен");
    }

    [RelayCommand]
    private void CopyAnswer()
    {
        if (string.IsNullOrEmpty(AnswerText))
        {
            return;
        }

        try
        {
            Clipboard.SetDataObject(AnswerText, copy: true);
            ShowNotice("Ответ скопирован");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            ShowNotice("Буфер обмена занят другой программой.");
        }
    }

    [RelayCommand]
    private void DismissError()
    {
        _sessionError = null;
        _hintError = null;
        RefreshStatus();
    }

    [RelayCommand]
    private void OpenSettings() => SettingsRequested?.Invoke();

    [RelayCommand]
    private void IncreaseFont() => FontSizeValue = Math.Min(28, FontSizeValue + 1);

    [RelayCommand]
    private void DecreaseFont() => FontSizeValue = Math.Max(10, FontSizeValue - 1);

    [RelayCommand]
    private void ToggleTheme() => IsDarkTheme = !IsDarkTheme;

    [RelayCommand]
    private void Minimize() => MinimizeRequested?.Invoke();

    [RelayCommand]
    private void CloseApp() => CloseRequested?.Invoke();

    partial void OnFontSizeValueChanged(double value)
    {
        _services.Settings.Overlay.FontSize = value;
        _services.SaveSettings();
    }

    partial void OnWindowOpacityChanged(double value)
    {
        _services.Settings.Overlay.Opacity = value;
        _services.SaveSettings();
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        _services.Settings.Overlay.Theme = value ? AppTheme.Dark : AppTheme.Light;
        _services.SaveSettings();
        ThemeChanged?.Invoke();
    }

    partial void OnIsAutoModeChanged(bool value)
    {
        _services.Settings.Hints.AutoMode = value;
        _services.Hints.AutoEnabled = value;
        _services.Hints.ResetProviderBlocks();
        _services.SaveSettings();
    }

    partial void OnGlassBlurChanged(bool value)
    {
        _services.Settings.Overlay.GlassBlur = value;
        _services.SaveSettings();
        GlassChanged?.Invoke();
    }

    partial void OnExcludeFromCaptureChanged(bool value)
    {
        _services.Settings.Overlay.ExcludeFromCapture = value;
        _services.SaveSettings();
        if (!_syncingExclusion)
        {
            ExclusionChanged?.Invoke();
        }
    }

    private string BuildAnswerHeader()
    {
        var profile = SteelCue.Core.Hints.HintProfiles.Find(_services.Settings.Hints.ProfileId);
        var header = "ПОДСКАЗКА · " + profile.Name.ToUpperInvariant();
        return _services.IsRealtimeMode ? header + " · REALTIME" : header;
    }

    private void Post(Action action)
    {
        if (!_dispatcher.HasShutdownStarted)
        {
            _dispatcher.InvokeAsync(action, DispatcherPriority.Normal);
        }
    }

    private void OnLevel(AudioSourceKind source, float level)
    {
        if (source == AudioSourceKind.System)
        {
            Volatile.Write(ref _systemLevelRaw, level);
        }
        else
        {
            Volatile.Write(ref _micLevelRaw, level);
        }
    }

    private void FlushUi()
    {
        SystemLevel = Smooth(SystemLevel, Volatile.Read(ref _systemLevelRaw));
        MicLevel = Smooth(MicLevel, Volatile.Read(ref _micLevelRaw));

        string? chunk = null;
        lock (_answerGate)
        {
            if (_answerDirty)
            {
                chunk = _pendingAnswer.ToString();
                _pendingAnswer.Clear();
                _answerDirty = false;
            }
        }

        if (chunk is not null)
        {
            AnswerText += chunk;
        }
    }

    private static double Smooth(double current, float target)
    {
        var perceptual = Math.Sqrt(Math.Clamp(target, 0f, 1f));
        return perceptual > current ? perceptual : current + (perceptual - current) * 0.25;
    }

    private void OnSessionState(SessionState state)
    {
        _sessionState = state;
        IsRunning = state is SessionState.Listening or SessionState.Paused;
        IsPaused = state == SessionState.Paused;
        IsTransitioning = state is SessionState.Loading or SessionState.Stopping;
        OnPropertyChanged(nameof(CanStop));

        if (state == SessionState.Stopped)
        {
            RemoveInterimLines();
            IsMicActive = false;
            Volatile.Write(ref _systemLevelRaw, 0f);
            Volatile.Write(ref _micLevelRaw, 0f);
        }

        RefreshStatus();
    }

    private void OnHealth(AudioSourceKind source, CaptureHealth health, string? message)
    {
        if (source == AudioSourceKind.Microphone)
        {
            IsMicActive = health == CaptureHealth.Running;
        }

        switch (health)
        {
            case CaptureHealth.Running:
                _captureError = null;
                break;
            case CaptureHealth.Reconnecting or CaptureHealth.Failed:
                _captureError = message ?? "Аудиоустройство недоступно.";
                break;
            case CaptureHealth.Stopped when _sessionState is SessionState.Stopped or SessionState.Stopping:
                _captureError = null;
                break;
        }

        RefreshStatus();
    }

    private void OnInterim(InterimTranscript interim)
    {
        if (string.IsNullOrEmpty(interim.Text))
        {
            if (_interimLines.Remove(interim.Speaker, out var existing))
            {
                Lines.Remove(existing);
            }

            return;
        }

        if (!_services.Settings.Speech.ShowInterim)
        {
            return;
        }

        if (_interimLines.TryGetValue(interim.Speaker, out var line))
        {
            line.Text = interim.Text;
        }
        else
        {
            line = new TranscriptLine(interim.Speaker, interim.Text, isInterim: true);
            _interimLines[interim.Speaker] = line;
            Lines.Add(line);
        }

        TranscriptChanged?.Invoke();
    }

    private void OnEntry(TranscriptEntry entry)
    {
        var insertAt = Lines.Count;
        foreach (var interim in _interimLines.Values)
        {
            insertAt = Math.Min(insertAt, Lines.IndexOf(interim));
        }

        Lines.Insert(insertAt, new TranscriptLine(entry.Speaker, entry.Text, isInterim: false));
        while (Lines.Count > MaxVisibleLines)
        {
            Lines.RemoveAt(0);
        }

        TranscriptChanged?.Invoke();
    }

    private void RemoveInterimLines()
    {
        foreach (var line in _interimLines.Values)
        {
            Lines.Remove(line);
        }

        _interimLines.Clear();
    }

    private void OnHintStarted(HintStarted started)
    {
        lock (_answerGate)
        {
            _activeRunId = started.RunId;
            _pendingAnswer.Clear();
            _answerDirty = false;
        }

        AnswerText = string.Empty;
        QuestionText = started.Question;
        _hintError = null;
        _generating = true;
        IsGenerating = true;
        RefreshStatus();
    }

    private void OnHintDelta(long runId, string text)
    {
        lock (_answerGate)
        {
            if (runId != _activeRunId)
            {
                return;
            }

            _pendingAnswer.Append(text);
            _answerDirty = true;
        }
    }

    private void OnHintFinished(HintFinished finished)
    {
        if (finished.RunId != Volatile.Read(ref _activeRunId))
        {
            return;
        }

        FlushUi();
        EndGeneration();
        if (finished.Truncated)
        {
            ShowNotice("Ответ обрезан лимитом токенов.");
        }
    }

    private void OnHintFailed(HintFailed failed)
    {
        if (failed.RunId == Volatile.Read(ref _activeRunId) || !_generating)
        {
            FlushUi();
            EndGeneration();
        }

        _hintError = failed.Message;
        RefreshStatus();
    }

    private void OnHintCancelled(long runId)
    {
        if (runId == Volatile.Read(ref _activeRunId))
        {
            FlushUi();
            EndGeneration();
        }
    }

    private void EndGeneration()
    {
        _generating = false;
        IsGenerating = false;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        var error = _captureError ?? _sessionError ?? _hintError;
        ErrorText = error ?? string.Empty;

        (Activity, StatusText) = error is not null
            ? (ActivityKind.Error, "Ошибка")
            : _generating
                ? (ActivityKind.Generating, "Генерирую")
                : _sessionState switch
                {
                    SessionState.Loading => (ActivityKind.Loading, "Загрузка модели"),
                    SessionState.Stopping => (ActivityKind.Loading, "Останавливаю"),
                    SessionState.Paused => (ActivityKind.Paused, "Пауза"),
                    SessionState.Listening when _recognizing => (ActivityKind.Recognizing, "Распознаю"),
                    SessionState.Listening => (ActivityKind.Listening, "Слушаю"),
                    _ => (ActivityKind.Stopped, "Остановлено"),
                };
    }
}
