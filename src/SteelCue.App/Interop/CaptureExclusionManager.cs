using System.Runtime.InteropServices;
using SteelCue.Core.Diagnostics;

namespace SteelCue.App.Interop;

/// <summary>
/// Исключает из захвата экрана все окна приложения, а не только главное:
/// всплывающие подсказки, выпадающие списки и диалоги — это отдельные окна верхнего уровня.
/// Хук WH_CALLWNDPROC на потоке интерфейса ставит WDA_EXCLUDEFROMCAPTURE
/// ещё до того, как окно впервые появится на экране.
/// </summary>
public sealed unsafe class CaptureExclusionManager : IDisposable
{
    private const int WH_CALLWNDPROC = 4;
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private const int WM_SHOWWINDOW = 0x0018;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint GA_ROOT = 2;

    private readonly HookProc _hookProc;
    private readonly EnumWindowsProc _enumProc;
    private readonly uint _threadId;
    private readonly HashSet<nint> _alwaysVisible = [];
    private nint _hook;
    private bool _enabled;
    private int _failures;

    public CaptureExclusionManager()
    {
        _hookProc = OnHook;
        _enumProc = (hwnd, _) =>
        {
            ApplyTo(hwnd, _enabled);
            return true;
        };
        _threadId = GetCurrentThreadId();
        _hook = SetWindowsHookExW(WH_CALLWNDPROC, _hookProc, 0, _threadId);
        if (_hook == 0)
        {
            Diag.Warn("Capture", $"Хук окон не установлен (код {Marshal.GetLastPInvokeError()}).");
        }
    }

    public bool Enabled => _enabled;

    /// <summary>Включает или выключает исключение для всех окон и проверяет результат на главном окне.</summary>
    public CaptureExclusionResult SetEnabled(bool enabled, nint primaryWindow)
    {
        _enabled = enabled;
        EnumThreadWindows(_threadId, _enumProc, 0);
        return CaptureExclusion.Apply(primaryWindow, enabled);
    }

    /// <summary>Для окна, созданное до включения хука или вне его потока.</summary>
    public void Ensure(nint hwnd)
    {
        if (_enabled)
        {
            ApplyTo(hwnd, true);
        }
    }

    /// <summary>
    /// Окно, которое всегда остаётся видимым при демонстрации экрана (окно тренировки).
    /// Вызывать до первого показа окна.
    /// </summary>
    public void KeepVisible(nint hwnd)
    {
        _alwaysVisible.Add(hwnd);
        ApplyTo(hwnd, false);
    }

    public void Forget(nint hwnd) => _alwaysVisible.Remove(hwnd);

    public void Dispose()
    {
        if (_hook != 0)
        {
            UnhookWindowsHookEx(_hook);
            _hook = 0;
        }
    }

    private nint OnHook(int code, nint wParam, nint lParam)
    {
        if (code >= 0 && _enabled && lParam != 0)
        {
            var message = (CWPSTRUCT*)lParam;
            var showing = message->message switch
            {
                WM_WINDOWPOSCHANGING => message->lParam != 0 && (((WINDOWPOS*)message->lParam)->flags & SWP_SHOWWINDOW) != 0,
                WM_SHOWWINDOW => message->wParam != 0,
                _ => false,
            };

            if (showing && GetAncestor(message->hwnd, GA_ROOT) == message->hwnd)
            {
                ApplyTo(message->hwnd, true);
            }
        }

        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private void ApplyTo(nint hwnd, bool exclude)
    {
        exclude &= !_alwaysVisible.Contains(hwnd);
        var wanted = exclude ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE;
        if (NativeMethods.GetWindowDisplayAffinity(hwnd, out var current) && current == wanted)
        {
            return;
        }

        if (!NativeMethods.SetWindowDisplayAffinity(hwnd, wanted) && _failures++ < 5)
        {
            Diag.Warn("Capture", $"Не удалось изменить захват окна (код {Marshal.GetLastPInvokeError()}).");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CWPSTRUCT
    {
        public nint lParam;
        public nint wParam;
        public int message;
        public nint hwnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public nint hwnd;
        public nint hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
    }

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, HookProc lpfn, nint hmod, uint dwThreadId);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    private static extern bool EnumThreadWindows(uint dwThreadId, EnumWindowsProc lpfn, nint lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
}
