using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using EditorKit.Lsp;

namespace EditorKit.Playground;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            var args = desktop.Args ?? [];
            int soak = Array.IndexOf(args, "--soak-seconds");
            bool smoke = args.Contains("--smoke") || soak >= 0;
            if (smoke) window.ShowActivated = false;
            var launch = Array.IndexOf(args, "--clangd");
            var stopping = new CancellationTokenSource();
            Task<LspSession>? server = null;
            window.Opened += async (_, _) =>
            {
                if (soak >= 0)
                {
                    if (!int.TryParse(args.ElementAtOrDefault(soak + 1), out int seconds) || seconds is < 10 or > 1800)
                    {
                        Console.Error.WriteLine("Expected --soak-seconds 10..1800");
                        desktop.Shutdown(2);
                        return;
                    }
                    desktop.Shutdown(await window.RunSoakAsync(TimeSpan.FromSeconds(seconds), stopping.Token));
                    return;
                }
                if (launch >= 0)
                {
                    try
                    {
                        var workspace = MainWindow.CppWorkspace();
                        server = LspSession.StartAsync(workspace, args.ElementAtOrDefault(launch + 1) ?? "",
                            ["--enable-config=false", "--background-index=false", "--pch-storage=memory", "-j=2"],
                            stopping.Token);
                        var session = await server;
                        if (stopping.IsCancellationRequested) return;
                        window.AttachCpp(workspace, session);
                    }
                    catch (Exception error)
                    {
                        Console.Error.WriteLine($"Could not start clangd ({error.GetType().Name}).");
                        if (smoke) { desktop.Shutdown(1); return; }
                    }
                }
                if (smoke) desktop.Shutdown(await window.RunSmokeAsync());
            };
            desktop.Exit += (_, _) =>
            {
                stopping.Cancel();
                if (server is not null)
                {
                    try { server.GetAwaiter().GetResult().DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                    catch (Exception) when (!server.IsCompletedSuccessfully) { }
                }
                stopping.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }
}
