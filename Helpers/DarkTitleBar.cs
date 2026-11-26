using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace AutoVeo.Helpers;

/// <summary>Makes the native title bar follow the app's dark theme (Windows 10 1809+; caption colors need Windows 11).</summary>
public static class DarkTitleBar
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Call once the window has a handle (e.g. from OnSourceInitialized).</summary>
    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !OperatingSystem.IsWindows()) return;

        try
        {
            var on = 1;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref on, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref on, sizeof(int));

            // COLORREF is 0x00BBGGRR. These are ignored (non-zero HRESULT) before Windows 11.
            var caption = 0x00140F0D;   // #0D0F14
            var text = 0x00FCFAF8;      // #F8FAFC
            var border = 0x00362823;    // #232836
            DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));
            DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(int));
            DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
        }
        catch (DllNotFoundException) { /* cosmetic only */ }
        catch (EntryPointNotFoundException) { /* cosmetic only */ }
    }
}
