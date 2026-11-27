using System.Runtime.InteropServices;

namespace SteelCue.App.Interop;

public enum CaptureExclusionState
{
    Off,
    Active,
    Unsupported,
    Failed,
}

public sealed record CaptureExclusionResult(CaptureExclusionState State, string Message);

/// <summary>
/// Исключение окна из захвата через документированный SetWindowDisplayAffinity.
/// Результат всегда перепроверяется через GetWindowDisplayAffinity.
/// </summary>
public static class CaptureExclusion
{
    /// <summary>WDA_EXCLUDEFROMCAPTURE появился в Windows 10 версии 2004.</summary>
    public const int MinimumBuild = 19041;

    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, MinimumBuild);

    public static CaptureExclusionResult Apply(nint hwnd, bool exclude)
    {
        if (hwnd == 0)
        {
            return new(CaptureExclusionState.Failed, "Окно ещё не создано.");
        }

        if (exclude && !IsSupported)
        {
            return new(CaptureExclusionState.Unsupported, "Нужна Windows 10 версии 2004 или новее.");
        }

        var requested = exclude ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE;
        if (!NativeMethods.SetWindowDisplayAffinity(hwnd, requested))
        {
            var error = Marshal.GetLastPInvokeError();
            return new(CaptureExclusionState.Failed, $"Windows отклонила запрос (код {error}).");
        }

        if (!NativeMethods.GetWindowDisplayAffinity(hwnd, out var actual))
        {
            var error = Marshal.GetLastPInvokeError();
            return new(CaptureExclusionState.Failed, $"Не удалось проверить результат (код {error}).");
        }

        if (actual != requested)
        {
            return new(CaptureExclusionState.Failed, $"Windows применила другое значение (0x{actual:X}).");
        }

        return exclude
            ? new(CaptureExclusionState.Active, "Исключено из стандартного захвата Windows")
            : new(CaptureExclusionState.Off, "Окно видно при демонстрации экрана");
    }
}
