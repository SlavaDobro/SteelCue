using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using SteelCue.App.Interop;
using SteelCue.App.Services;
using SteelCue.App.ViewModels;
using SteelCue.Core.Settings;

namespace SteelCue.App.Views;

public partial class OverlayWindow : Window
{
    private readonly AppServices _services;
    private readonly MainViewModel _viewModel;
    private readonly CaptureExclusionManager _exclusion;
    private OverlayChrome? _chrome;
    private GlobalHotkeys? _hotkeys;
    private SettingsWindow? _settingsWindow;
    private bool _closing;

    public OverlayWindow(AppServices services, MainViewModel viewModel, CaptureExclusionManager exclusion)
    {
        InitializeComponent();
        _services = services;
        _viewModel = viewModel;
        _exclusion = exclusion;
        DataContext = viewModel;

        var overlay = services.Settings.Overlay;
        Width = Math.Max(MinWidth, overlay.Width);
        Height = Math.Max(MinHeight, overlay.Height);
        if (overlay.Left is { } left && overlay.Top is { } top)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            var area = SystemParameters.WorkArea;
            Left = area.Right - Width - 24;
            Top = area.Top + 24;
        }

        viewModel.TranscriptChanged += () => Dispatcher.InvokeAsync(ScrollTranscriptIfAtEnd);
        viewModel.SettingsRequested += OpenSettings;
        viewModel.ExclusionChanged += ApplyExclusion;
        viewModel.ThemeChanged += () =>
        {
            ((App)Application.Current).ApplyTheme(services.Settings.Overlay.Theme);
            ApplyGlass();
        };
        viewModel.GlassChanged += ApplyGlass;
        viewModel.MinimizeRequested += () => WindowState = WindowState.Minimized;
        viewModel.CloseRequested += () => Close();
        viewModel.CustomQuestionRequested += OpenQuestionDialog;
        viewModel.PracticeRequested += OpenPractice;
    }

    private PracticeWindow? _practiceWindow;

    private void OpenPractice()
    {
        if (_practiceWindow is not null)
        {
            if (_practiceWindow.WindowState == WindowState.Minimized)
            {
                _practiceWindow.WindowState = WindowState.Normal;
            }

            _practiceWindow.Activate();
            return;
        }

        var window = new PracticeWindow(new PracticeViewModel(_services, Dispatcher));
        var handle = new WindowInteropHelper(window).EnsureHandle();
        // Тренировка — не подсказка во время разговора: окно остаётся видимым при демонстрации экрана.
        _exclusion.KeepVisible(handle);
        window.Closed += (_, _) =>
        {
            _exclusion.Forget(handle);
            _practiceWindow = null;
        };
        _practiceWindow = window;
        window.Show();
        window.Activate();
    }

    public IReadOnlyDictionary<HotkeyAction, string> ApplyHotkeys()
    {
        if (_hotkeys is null)
        {
            return new Dictionary<HotkeyAction, string>();
        }

        var keys = _services.Settings.Hotkeys;
        var problems = _hotkeys.Apply(new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.Ask] = keys.Ask,
            [HotkeyAction.StartStop] = keys.StartStop,
            [HotkeyAction.Pause] = keys.Pause,
            [HotkeyAction.Cancel] = keys.Cancel,
            [HotkeyAction.ClearContext] = keys.ClearContext,
            [HotkeyAction.ToggleAuto] = keys.ToggleAuto,
            [HotkeyAction.ToggleOverlay] = keys.ToggleOverlay,
            [HotkeyAction.Screen] = keys.Screen,
            [HotkeyAction.CustomQuestion] = keys.CustomQuestion,
        });

        if (problems.Count > 0)
        {
            _viewModel.ShowPersistentNotice(
                $"Не назначено горячих клавиш: {problems.Count}. Они заняты или неверны, измените их в настройках.");
        }

        return problems;
    }

    public void SuspendHotkeys() => _hotkeys?.UnregisterAll();

    /// <summary>Включает размытие под окном; если Windows не смогла, делает фон плотнее для читаемости.</summary>
    public void ApplyGlass()
    {
        var tint = Application.Current.TryFindResource("CueBlurTint") is uint value ? value : 0x99281A10u;
        var blurred = GlassEffect.Apply(new WindowInteropHelper(this).Handle, _services.Settings.Overlay.GlassBlur, tint);
        if (blurred)
        {
            GlassBase.Background = System.Windows.Media.Brushes.Transparent;
        }
        else
        {
            GlassBase.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "CueGlassFallback");
        }
    }

    public void ApplyExclusion()
    {
        var exclude = _services.Settings.Overlay.ExcludeFromCapture;
        var result = _exclusion.SetEnabled(exclude, new WindowInteropHelper(this).Handle);
        _viewModel.SetExclusionResult(result);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var source = (HwndSource)PresentationSource.FromVisual(this)!;
        _chrome = new OverlayChrome(this, source);
        _chrome.Attach(Header, DragEdges.Move);
        _chrome.Attach(GripLeft, DragEdges.Left);
        _chrome.Attach(GripRight, DragEdges.Right);
        _chrome.Attach(GripTop, DragEdges.Top);
        _chrome.Attach(GripBottom, DragEdges.Bottom);
        _chrome.Attach(GripTopLeft, DragEdges.Top | DragEdges.Left);
        _chrome.Attach(GripTopRight, DragEdges.Top | DragEdges.Right);
        _chrome.Attach(GripBottomLeft, DragEdges.Bottom | DragEdges.Left);
        _chrome.Attach(GripBottomRight, DragEdges.Bottom | DragEdges.Right);

        if (!_chrome.IsOnScreen())
        {
            var area = SystemParameters.WorkArea;
            Left = area.Right - Width - 24;
            Top = area.Top + 24;
        }

        _hotkeys = new GlobalHotkeys(source);
        _hotkeys.Pressed += OnHotkey;
        ApplyHotkeys();

        // Вызывается до первого показа окна: оно не попадёт в захват ни на кадр.
        ApplyExclusion();
        ApplyGlass();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (_closing)
        {
            return;
        }

        _closing = true;
        var overlay = _services.Settings.Overlay;
        if (WindowState == WindowState.Normal)
        {
            overlay.Left = Left;
            overlay.Top = Top;
            overlay.Width = ActualWidth;
            overlay.Height = ActualHeight;
        }

        _services.SaveSettings();
        _settingsWindow?.Close();
        _practiceWindow?.Close();
        _hotkeys?.Dispose();
        _hotkeys = null;
        Hide();

        e.Cancel = true;
        _ = ExitAfterCloseAsync();
    }

    private async Task ExitAfterCloseAsync() => await ((App)Application.Current).ExitAsync();

    private void OnHotkey(HotkeyAction action)
    {
        if (action == HotkeyAction.ToggleOverlay)
        {
            ToggleVisibility();
            return;
        }

        if (action == HotkeyAction.CustomQuestion)
        {
            OpenQuestionDialog();
            return;
        }

        _viewModel.HandleHotkey(action);
    }

    private void ToggleVisibility()
    {
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            Hide();
            return;
        }

        // ShowActivated=False: окно появляется, но фокус остаётся в текущей программе.
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Topmost = false;
        Topmost = true;
    }

    private bool _questionOpen;

    private async void OpenQuestionDialog()
    {
        if (_questionOpen)
        {
            return;
        }

        _questionOpen = true;
        try
        {
            // Снимок делаем до открытия окна вопроса, чтобы на нём был экран пользователя.
            var screenshot = _viewModel.TryCaptureScreen();
            var dialog = new QuestionWindow(this);
            if (dialog.ShowDialog() == true)
            {
                await _viewModel.SubmitCustomAsync(dialog.Question, dialog.WantsScreenshot ? screenshot : null);
            }
        }
        finally
        {
            _questionOpen = false;
        }
    }

    private void OpenSettings(int tab)
    {
        if (_settingsWindow is not null)
        {
            _settingsWindow.SelectTab(tab);
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_services, this, _viewModel, tab);
        _exclusion.Ensure(new WindowInteropHelper(_settingsWindow).EnsureHandle());
        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            // Ключ или модель могли появиться без «Сохранить»: обновляем чек-лист.
            _viewModel.RefreshSetup();
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private void ScrollTranscriptIfAtEnd()
    {
        var scroll = TranscriptScroll;
        var atEnd = scroll.VerticalOffset >= scroll.ScrollableHeight - 48;
        if (atEnd)
        {
            scroll.ScrollToEnd();
        }
    }
}
