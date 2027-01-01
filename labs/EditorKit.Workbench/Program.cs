using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using EditorKit.Lsp;

namespace EditorKit.Workbench;

internal sealed class App(LspSession? python) : Application
{
    [STAThread]
    public static int Main(string[] args)
    {
        LspSession? server = null;
        try
        {
            int option = Array.IndexOf(args, "--pyright");
            if (option >= 0)
            {
                if (option + 1 >= args.Length || !Path.IsPathFullyQualified(args[option + 1]))
                    throw new ArgumentException("Supply an absolute path to a trusted pyright-langserver.");
                string root = Path.Combine(AppContext.BaseDirectory, "Assets", "Python");
                LspDocument Read(string file) => new(file, "python", new(File.ReadAllText(Path.Combine(root, file))));
                var workspace = new LspWorkspace(root, [Read("pricing.py"), Read("checkout.py")]) { EnableEditProposals = true };
                server = LspSession.StartAsync(workspace, args[option + 1], ["--stdio"]).GetAwaiter().GetResult();
            }
            var app = AppBuilder.Configure(() => new App(server)).UsePlatformDetect();
            if (OperatingSystem.IsMacOS() && args.Contains("--smoke"))
                app.With(new MacOSPlatformOptions { ShowInDock = false });
            return app.StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            if (server != null) server.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new WorkbenchWindow();
            if (python != null) window.AttachPython(python, !desktop.Args!.Contains("--smoke"));
            desktop.MainWindow = window;
            if (desktop.Args?.Contains("--smoke") == true)
            {
                window.ShowActivated = false;
                window.Opened += async (_, _) =>
                {
                    try { await window.SmokeAsync(); desktop.Shutdown(0); }
                    catch (Exception error) { Console.Error.WriteLine(error); desktop.Shutdown(1); }
                };
            }
        }
        base.OnFrameworkInitializationCompleted();
    }
}
