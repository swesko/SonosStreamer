using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SonosStreamer.App;

/// <summary>Two small requests to Windows itself.</summary>
internal static class WindowsFeatures
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    /// <summary>Asks for a dark title bar, to match the app (ignored by old Windows versions).</summary>
    public static void UseDarkTitleBar(Window window)
    {
        try
        {
            int on = 1;
            DwmSetWindowAttribute(new WindowInteropHelper(window).Handle, 20, ref on, sizeof(int));
        }
        catch { /* only cosmetic */ }
    }

    /// <summary>
    /// Stops the PC from falling asleep while it is feeding music to Sonos.
    /// The screen may still switch off. Must always be called from the same thread.
    /// </summary>
    public static void KeepAwake(bool on)
    {
        const uint continuous = 0x80000000, systemRequired = 0x00000001;
        try { SetThreadExecutionState(on ? continuous | systemRequired : continuous); }
        catch { /* the PC may sleep; nothing else breaks */ }
    }
}
