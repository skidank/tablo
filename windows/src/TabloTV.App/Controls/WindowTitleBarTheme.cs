using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TabloTV.App.Controls;

/// <summary>
/// Matches the native title bar to the app's light/dark palette.
///
/// <para>App.xaml deliberately cancels Fluent's implicit <c>Window</c> style
/// (it was drawing chrome over the video in LibVLCSharp's overlay window), so
/// title-bar theming has to be asked for explicitly. DWM does it directly, which
/// works on Windows 10 2004+ and Windows 11 and fails harmlessly on anything
/// older.</para>
/// </summary>
public static class WindowTitleBarTheme
{
    private const int UseImmersiveDarkMode = 20;

    /// <summary>Windows 10 builds before 19041 used attribute 19 for the same thing.</summary>
    private const int UseImmersiveDarkModeLegacy = 19;

    public static void Apply(Window window, bool dark)
    {
        IntPtr handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
        {
            // Not yet realised; SourceInitialized will call back.
            return;
        }

        int value = dark ? 1 : 0;
        try
        {
            if (DwmSetWindowAttribute(handle, UseImmersiveDarkMode, ref value, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(handle, UseImmersiveDarkModeLegacy, ref value, sizeof(int));
            }
        }
        catch (DllNotFoundException)
        {
            // No DWM: leave the title bar as the system drew it.
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}
