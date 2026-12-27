using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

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
            if (desktop.Args?.Contains("--smoke") == true)
            {
                window.ShowActivated = false;
                window.Opened += async (_, _) => desktop.Shutdown(await window.RunSmokeAsync());
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
