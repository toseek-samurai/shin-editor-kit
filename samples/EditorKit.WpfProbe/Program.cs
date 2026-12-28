using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using EditorKit.Wpf;

namespace EditorKit.WpfProbe;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        bool smoke = args.Contains("--smoke");
        var app = new Application();
        var document = SettingsSample.Create();
        var language = SettingsSample.Language();

        CodeEditor View(string name, int size)
        {
            var view = new CodeEditor
            {
                Document = document, LanguageServices = language, TabSize = 2, FontSize = size, IsDarkTheme = true
            };
            AutomationProperties.SetName(view, name);
            return view;
        }

        var left = View("Settings view A", 16);
        var right = View("Settings view B", 14);
        AutomationProperties.SetAutomationId(left, "SettingsSource");
        AutomationProperties.SetAutomationId(right, "SettingsPeer");
        var grid = new Grid { Background = new SolidColorBrush(Color.FromRgb(47, 51, 63)) };
        grid.ColumnDefinitions.Add(new() { MinWidth = 250 });
        grid.ColumnDefinitions.Add(new() { Width = new GridLength(4) });
        grid.ColumnDefinitions.Add(new() { MinWidth = 250 });
        grid.Children.Add(left);
        grid.Children.Add(right);
        Grid.SetColumn(right, 2);
        var split = new GridSplitter { HorizontalAlignment = HorizontalAlignment.Stretch, Background = Brushes.Transparent };
        Grid.SetColumn(split, 1);
        grid.Children.Add(split);

        var root = new DockPanel { Background = new SolidColorBrush(Color.FromRgb(33, 36, 45)) };
        var header = new DockPanel { Margin = new Thickness(18, 13, 18, 13) };
        var title = new TextBlock { Text = "settings.json", Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, FontSize = 15 };
        var options = new StackPanel { Orientation = Orientation.Horizontal };
        CheckBox Toggle(string text, bool initial, Action<bool> apply)
        {
            var option = new CheckBox
            {
                Content = text, Foreground = Brushes.WhiteSmoke, IsChecked = initial,
                Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
            };
            option.Checked += (_, _) => apply(true);
            option.Unchecked += (_, _) => apply(false);
            options.Children.Add(option);
            return option;
        }
        Toggle("Wrap lines", false, value => left.WrapLines = right.WrapLines = value);
        Toggle("Line numbers", true, value => left.ShowLineNumbers = right.ShowLineNumbers = value);
        var dark = Toggle("Dark theme", true, value => left.IsDarkTheme = right.IsDarkTheme = value);
        DockPanel.SetDock(options, Dock.Right);
        header.Children.Add(options);
        header.Children.Add(title);
        var status = new TextBlock { Margin = new Thickness(18, 7, 18, 8), Foreground = Brushes.Aquamarine };
        void Refresh()
        {
            var view = right.IsKeyboardFocused ? right : left;
            var caret = view.Caret;
            string issues = view.Analysis?.Diagnostics.Length switch
            {
                null => "Checking...", 0 => "No issues", 1 => "1 issue", var count => $"{count} issues"
            };
            status.Text = $"JSON     /     Ln {caret.Line + 1}, Col {caret.Column + 1}     /     {issues}     /     Revision {document.Version}";
        }
        foreach (var view in new[] { left, right })
        {
            view.AnalysisChanged += (_, _) => Refresh();
            view.SelectionChanged += (_, _) => Refresh();
            view.GotKeyboardFocus += (_, _) => Refresh();
        }
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(status, Dock.Bottom);
        root.Children.Add(header);
        root.Children.Add(status);
        root.Children.Add(grid);
        var window = new Window
        {
            Title = "EditorKit  /  WPF", Width = 1040, Height = 690, MinHeight = 360, MinWidth = 610,
            Background = root.Background,
            ShowActivated = !smoke, Content = root, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        window.ContentRendered += async (_, _) =>
        {
            if (!smoke) { left.Focus(); return; }
            try
            {
                await Smoke.CheckAsync(window, grid, left, right, dark);
                app.Shutdown(0);
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error);
                app.Shutdown(1);
            }
        };
        Refresh();
        return app.Run(window);
    }
}
