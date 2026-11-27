using System.Runtime.InteropServices;

namespace RightToolbox.Worker;

/// <summary>
/// 固定进程 DPI 感知级别：WinRT 的图像渲染（Windows.Data.Pdf）会按感知级别缩放输出，
/// 不固定的话同一份 PDF 在 125% / 150% 缩放的显示器上会渲染出不同像素尺寸。
/// </summary>
internal static class NativeDpi
{
    private const int DpiAwarenessContextPerMonitorAwareV2 = -4;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetProcessDpiAwarenessContext(nint value);

    public static void SetPerMonitorV2() => SetProcessDpiAwarenessContext(DpiAwarenessContextPerMonitorAwareV2);
}
