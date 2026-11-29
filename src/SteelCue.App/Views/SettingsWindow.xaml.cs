using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using SteelCue.App.Interop;
using SteelCue.App.Services;
using SteelCue.App.ViewModels;
using SteelCue.Core.Hotkeys;
using SteelCue.Core.Settings;

namespace SteelCue.App.Views;

public partial class SettingsWindow : Window
{
    private readonly AppServices _services;
    private readonly OverlayWindow _owner;
    private readonly SettingsViewModel _viewModel;

    public SettingsWindow(AppServices services, OverlayWindow owner, MainViewModel overlay, int initialTab = 0)
    {
        Overlay = overlay;
        InitializeComponent();
        _services = services;
        _owner = owner;
        Owner = owner;
        _viewModel = new SettingsViewModel(services);
        DataContext = _viewModel;

        _viewModel.CloseRequested += Close;
        SelectTab(initialTab);
        Closing += OnClosingWithChanges;
        _viewModel.Saved += OnSaved;
        _viewModel.FilesRequested += OnFilesRequested;
        Closed += (_, _) =>
        {
            _viewModel.CancelDownload();
            KeyBox.Clear();
            _owner.ApplyHotkeys();
        };
    }

    /// <summary>Вкладка «Окно» меняет параметры оверлея сразу.</summary>
    public MainViewModel Overlay { get; }

    public void SelectTab(int index) => Tabs.SelectedIndex = Math.Clamp(index, 0, Tabs.Items.Count - 1);

    /// <summary>Не теряем изменения: если что-то поменяли и не сохранили, спрашиваем.</summary>
    private void OnClosingWithChanges(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_viewModel.HasUnsavedChanges())
        {
            return;
        }

        var answer = MessageBox.Show(this, "Сохранить изменения в настройках?", "SteelCue",
            MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel)
        {
            e.Cancel = true;
        }
        else if (answer == MessageBoxResult.Yes)
        {
            _viewModel.SaveCommand.Execute(null);
            e.Cancel = _viewModel.HasUnsavedChanges();
        }
    }

    private void OnSaved(AppSettings settings, IReadOnlyList<HotkeyRow> rows)
    {
        _services.ReplaceSettings(settings);
        Overlay.ReloadFromSettings();

        var problems = _owner.ApplyHotkeys();
        foreach (var row in rows)
        {
            row.Problem = problems.GetValueOrDefault(row.Action, string.Empty);
        }
    }

    private async void OnFilesRequested()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Файлы для справки",
            Filter = DocumentImporter.DialogFilter,
            Multiselect = true,
        };

        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.ImportFilesAsync(dialog.FileNames);
        }
    }

    private void OnSaveKey(object sender, RoutedEventArgs e)
    {
        _viewModel.SaveKey(KeyBox.Password);
        KeyBox.Clear();
    }

    private void OnHotkeyFocus(object sender, KeyboardFocusChangedEventArgs e) => _owner.SuspendHotkeys();

    private void OnHotkeyBlur(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is not TextBox { Tag: HotkeyRow })
        {
            _owner.ApplyHotkeys();
        }
    }

    private void OnHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { Tag: HotkeyRow row })
        {
            return;
        }

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.Tab && Keyboard.Modifiers == ModifierKeys.None)
        {
            return;
        }

        e.Handled = true;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        var modifiers = HotkeyModifiers.None;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            modifiers |= HotkeyModifiers.Control;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))
        {
            modifiers |= HotkeyModifiers.Alt;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            modifiers |= HotkeyModifiers.Shift;
        }

        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows))
        {
            modifiers |= HotkeyModifiers.Win;
        }

        if (modifiers == HotkeyModifiers.None && key is Key.Delete or Key.Back)
        {
            row.Gesture = string.Empty;
            row.Problem = string.Empty;
            return;
        }

        var virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (!HotkeyGesture.IsAllowed(modifiers, virtualKey))
        {
            row.Problem = "Нужен Ctrl, Alt или Win";
            return;
        }

        row.Gesture = new HotkeyGesture(modifiers, virtualKey).ToString();
        row.Problem = string.Empty;
    }
}
