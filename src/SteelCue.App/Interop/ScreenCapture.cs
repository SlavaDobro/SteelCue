using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SteelCue.Core.Llm;

namespace SteelCue.App.Interop;

/// <summary>
/// Снимок монитора, на котором находится активное окно пользователя.
/// Снимок живёт только в памяти: на диск он не пишется и в журнал не попадает.
/// Окна SteelCue на снимок не попадают, если включено исключение из захвата.
/// </summary>
public static class ScreenCapture
{
    /// <summary>Длинная сторона, после которой картинку уменьшаем: модели лучше всего работают с ~1,5 Мп.</summary>
    public const int MaxLongSide = 1568;

    private const int SRCCOPY = 0x00CC0020;
    private const int CAPTUREBLT = 0x40000000;
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;

    public static LlmImage CaptureActiveMonitor()
    {
        var monitor = MonitorFromWindow(GetForegroundWindow(), MONITOR_DEFAULTTOPRIMARY);
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        var bounds = info.rcMonitor;
        var width = bounds.Right - bounds.Left;
        var height = bounds.Bottom - bounds.Top;

        var screenDc = GetDC(0);
        var memoryDc = CreateCompatibleDC(screenDc);
        var bitmap = CreateCompatibleBitmap(screenDc, width, height);
        var previous = SelectObject(memoryDc, bitmap);
        try
        {
            if (!BitBlt(memoryDc, 0, 0, width, height, screenDc, bounds.Left, bounds.Top, SRCCOPY | CAPTUREBLT))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            SelectObject(memoryDc, previous);
            BitmapSource image = Imaging.CreateBitmapSourceFromHBitmap(bitmap, 0, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

            var scale = Math.Min(1.0, MaxLongSide / (double)Math.Max(width, height));
            if (scale < 1.0)
            {
                image = new TransformedBitmap(image, new ScaleTransform(scale, scale));
            }

            var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return new LlmImage("image/jpeg", stream.ToArray(), image.PixelWidth, image.PixelHeight);
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(memoryDc);
            ReleaseDC(0, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetMonitorInfo(nint monitor, ref MONITORINFO info);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hwnd, nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint dc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleBitmap(nint dc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint dc, nint obj);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool BitBlt(nint dest, int x, int y, int width, int height, nint source, int sx, int sy, int rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint obj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint dc);
}
