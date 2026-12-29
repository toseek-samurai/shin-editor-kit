using Avalonia;

namespace EditorKit.Playground;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var app = AppBuilder.Configure<App>().UsePlatformDetect();
        if (OperatingSystem.IsMacOS() && Automated(args))
            app.With(new MacOSPlatformOptions { ShowInDock = false });
        return app.StartWithClassicDesktopLifetime(args);
    }

    internal static bool Automated(string[] args) =>
        args.Contains("--smoke") || args.Contains("--large-smoke") || args.Contains("--soak-seconds");
}
