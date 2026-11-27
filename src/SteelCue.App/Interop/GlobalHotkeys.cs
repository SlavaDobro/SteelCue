using System.Runtime.InteropServices;
using System.Windows.Interop;
using SteelCue.Core.Diagnostics;
using SteelCue.Core.Hotkeys;

namespace SteelCue.App.Interop;

public enum HotkeyAction
{
    Ask = 1,
    StartStop,
    Pause,
    Cancel,
    ClearContext,
    ToggleAuto,
    ToggleOverlay,
    Screen,
    CustomQuestion,
}

/// <summary>Глобальные горячие клавиши через RegisterHotKey.</summary>
public sealed class GlobalHotkeys : IDisposable
{
    private readonly HwndSource _source;
    private readonly HashSet<int> _registered = [];

    public GlobalHotkeys(HwndSource source)
    {
        _source = source;
        _source.AddHook(WndProc);
    }

    public event Action<HotkeyAction>? Pressed;

    /// <summary>Регистрирует набор и возвращает описание сочетаний, которые занять не удалось.</summary>
    public IReadOnlyDictionary<HotkeyAction, string> Apply(IReadOnlyDictionary<HotkeyAction, string> bindings)
    {
        UnregisterAll();
        var problems = new Dictionary<HotkeyAction, string>();
        var used = new Dictionary<HotkeyGesture, HotkeyAction>();

        foreach (var (action, text) in bindings)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                continue;
            }

            if (!HotkeyGesture.TryParse(text, out var parsed))
            {
                problems[action] = "Некорректное сочетание";
                continue;
            }

            var gesture = parsed.Value;
            if (!used.TryAdd(gesture, action))
            {
                problems[action] = "Сочетание уже назначено другому действию";
                continue;
            }

            var modifiers = (uint)gesture.Modifiers | NativeMethods.MOD_NOREPEAT;
            if (NativeMethods.RegisterHotKey(_source.Handle, (int)action, modifiers, gesture.VirtualKey))
            {
                _registered.Add((int)action);
            }
            else
            {
                var error = Marshal.GetLastPInvokeError();
                Diag.Warn("Hotkeys", $"Не удалось зарегистрировать {action}: код {error}.");
                problems[action] = error == NativeMethods.ERROR_HOTKEY_ALREADY_REGISTERED
                    ? "Занято другой программой"
                    : $"Ошибка Windows {error}";
            }
        }

        return problems;
    }

    public void UnregisterAll()
    {
        foreach (var id in _registered)
        {
            NativeMethods.UnregisterHotKey(_source.Handle, id);
        }

        _registered.Clear();
    }

    public void Dispose()
    {
        UnregisterAll();
        _source.RemoveHook(WndProc);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && _registered.Contains((int)wParam))
        {
            handled = true;
            Pressed?.Invoke((HotkeyAction)(int)wParam);
        }

        return 0;
    }
}
