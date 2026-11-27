using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace SteelCue.App.Interop;

[Flags]
public enum DragEdges
{
    None = 0,
    Left = 1,
    Top = 2,
    Right = 4,
    Bottom = 8,
    Move = 16,
}

/// <summary>
/// Делает окно неактивируемым и реализует перетаскивание и изменение размера вручную:
/// системный режим перемещения активировал бы окно и забирал фокус у текущего приложения.
/// </summary>
public sealed class OverlayChrome
{
    private readonly Window _window;
    private readonly nint _hwnd;

    private DragEdges _edges;
    private NativeMethods.POINT _startCursor;
    private NativeMethods.RECT _startRect;
    private double _dpiX = 1;
    private double _dpiY = 1;

    public OverlayChrome(Window window, HwndSource source)
    {
        _window = window;
        _hwnd = source.Handle;

        var style = (long)NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLongPtr(
            _hwnd,
            NativeMethods.GWL_EXSTYLE,
            (nint)(style | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_APPWINDOW));

        source.AddHook(WndProc);
    }

    public void Attach(FrameworkElement handle, DragEdges edges)
    {
        handle.MouseLeftButtonDown += (_, args) =>
        {
            if (Begin(edges))
            {
                handle.CaptureMouse();
                args.Handled = true;
            }
        };

        handle.MouseMove += (_, _) =>
        {
            if (_edges != DragEdges.None && handle.IsMouseCaptured)
            {
                Update();
            }
        };

        handle.MouseLeftButtonUp += (_, args) =>
        {
            if (handle.IsMouseCaptured)
            {
                handle.ReleaseMouseCapture();
                args.Handled = true;
            }
        };

        handle.LostMouseCapture += (_, _) =>
        {
            if (_edges != DragEdges.None)
            {
                _edges = DragEdges.None;
                SyncWindowBounds();
            }
        };
    }

    /// <summary>Возвращает окно на экран, если сохранённая позиция оказалась за пределами мониторов.</summary>
    public bool IsOnScreen()
    {
        if (!NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return true;
        }

        return NativeMethods.MonitorFromRect(rect, NativeMethods.MONITOR_DEFAULTTONULL) != 0;
    }

    private bool Begin(DragEdges edges)
    {
        if (!NativeMethods.GetCursorPos(out _startCursor) || !NativeMethods.GetWindowRect(_hwnd, out _startRect))
        {
            return false;
        }

        var dpi = PresentationSource.FromVisual(_window)?.CompositionTarget?.TransformToDevice;
        _dpiX = dpi?.M11 ?? 1;
        _dpiY = dpi?.M22 ?? 1;
        _edges = edges;
        return true;
    }

    private void Update()
    {
        if (!NativeMethods.GetCursorPos(out var cursor))
        {
            return;
        }

        var dx = cursor.X - _startCursor.X;
        var dy = cursor.Y - _startCursor.Y;
        var rect = _startRect;

        if (_edges == DragEdges.Move)
        {
            NativeMethods.SetWindowPos(
                _hwnd, 0, rect.Left + dx, rect.Top + dy, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            return;
        }

        var minWidth = (int)Math.Ceiling(_window.MinWidth * _dpiX);
        var minHeight = (int)Math.Ceiling(_window.MinHeight * _dpiY);

        if (_edges.HasFlag(DragEdges.Left))
        {
            rect.Left = Math.Min(rect.Left + dx, rect.Right - minWidth);
        }

        if (_edges.HasFlag(DragEdges.Right))
        {
            rect.Right = Math.Max(rect.Right + dx, rect.Left + minWidth);
        }

        if (_edges.HasFlag(DragEdges.Top))
        {
            rect.Top = Math.Min(rect.Top + dy, rect.Bottom - minHeight);
        }

        if (_edges.HasFlag(DragEdges.Bottom))
        {
            rect.Bottom = Math.Max(rect.Bottom + dy, rect.Top + minHeight);
        }

        NativeMethods.SetWindowPos(
            _hwnd, 0, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private void SyncWindowBounds()
    {
        if (!NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        _window.Left = rect.Left / _dpiX;
        _window.Top = rect.Top / _dpiY;
        _window.Width = (rect.Right - rect.Left) / _dpiX;
        _window.Height = (rect.Bottom - rect.Top) / _dpiY;
    }

    private static nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_MOUSEACTIVATE)
        {
            handled = true;
            return NativeMethods.MA_NOACTIVATE;
        }

        return 0;
    }
}
