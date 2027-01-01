using Avalonia;
using System;
using System.Runtime.InteropServices;

namespace MpvPlayer;

/// <summary>
/// The entry point of the application.
/// </summary>
class Program
{
    /// <summary>
    /// Starts the application.
    /// </summary>
    /// <remarks>
    /// Initialization code. Don't use any Avalonia, third-party APIs or any
    /// SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    /// yet and stuff might break.
    /// </remarks>
    /// <param name="args">Command line arguments. They are only passed to Avalonia.</param>
    [STAThread]
    public static void Main(string[] args)
    {
        // libmpv does not start if the system language uses a decimal comma
        if (OperatingSystem.IsLinux()) setlocale(LcNumeric, "C");

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    // The number of LC_NUMERIC in the C library of Linux
    private const int LcNumeric = 1;

    [DllImport("libc")]
    private static extern IntPtr setlocale(int category, string locale);

    /// <summary>
    /// Avalonia configuration, don't remove; also used by visual designer.
    /// </summary>
    /// <returns>The configured application builder.</returns>
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // The mpv video control can draw with OpenGL ES. ANGLE provides it on Windows;
            // software rendering is the fallback.
            .With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software]
            })
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
