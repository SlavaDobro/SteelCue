using System.Runtime.InteropServices;
using SteelCue.Core.Diagnostics;

namespace SteelCue.App.Interop;

/// <summary>
/// Эффект матового стекла: размытие того, что под окном.
/// Стандартные Mica и Acrylic (DwmSetWindowAttribute) у неактивного окна заменяются сплошной заливкой,
/// а окно подсказок не активируется никогда. Поэтому используется SetWindowCompositionAttribute:
/// функция не описана в документации Windows, и если она не сработает, окно просто станет
/// полупрозрачным без размытия. На работу программы это не влияет.
/// </summary>
public static class GlassEffect
{
    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_DISABLED = 0;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    /// <param name="tintAbgr">Цвет подложки в формате AABBGGRR.</param>
    /// <returns>true, если Windows включила размытие.</returns>
    public static bool Apply(nint hwnd, bool enabled, uint tintAbgr)
    {
        if (hwnd == 0)
        {
            return false;
        }

        // Скругление углов Windows 11: обрезает и размытие, чтобы углы не торчали квадратом.
        var corner = DWMWCP_ROUND;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

        var policy = new AccentPolicy
        {
            AccentState = enabled ? ACCENT_ENABLE_ACRYLICBLURBEHIND : ACCENT_DISABLED,
            GradientColor = unchecked((int)tintAbgr),
        };

        var size = Marshal.SizeOf<AccentPolicy>();
        var pointer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, pointer, false);
            var data = new WindowCompositionAttributeData { Attribute = WCA_ACCENT_POLICY, Data = pointer, SizeOfData = size };
            var ok = SetWindowCompositionAttribute(hwnd, ref data) != 0;
            if (enabled && !ok)
            {
                Diag.Warn("Glass", "Windows не включила размытие фона, окно будет полупрозрачным.");
            }

            return enabled && ok;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            Diag.Warn("Glass", "Размытие фона недоступно в этой версии Windows.");
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public nint Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(nint hwnd, ref WindowCompositionAttributeData data);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
}
