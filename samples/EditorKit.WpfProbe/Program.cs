using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EditorKit.Core;

namespace EditorKit.WpfProbe;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var app = new Application();
        var doc = new EditorDocument("""
            type Orbit = {
              radius: number;
              period: number;
            };

            const earth: Orbit = {
              radius: 1,
              period: 365.25,
            };
            """);
        using var left = new ProbeView(doc, 17);
        using var right = new ProbeView(doc, 14);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new());
        grid.Children.Add(left);
        grid.Children.Add(right);
        Grid.SetColumn(right, 1);
        var window = new Window
        {
            Title = "EditorKit · WPF probe", Width = 960, Height = 600,
            Background = Brushes.White, Content = grid, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        window.ContentRendered += (_, _) =>
        {
            left.Focus();
            if (!args.Contains("--smoke")) return;
            var before = doc.GetText();
            left.Session.Select(new(0, 5), new(0, 10));
            left.Session.Insert("Planet");
            bool shared = right.Session.Document.GetLine(0) == "type Planet = {";
            right.Session.Undo();
            var basis = doc.Snapshot;
            right.Session.Select(default, new(3, 0));
            right.Session.Indent();
            bool atomic = doc.Version == basis.Version + 1 && doc.GetLine(2).StartsWith("    ");
            left.Session.Undo();
            app.Shutdown(shared && atomic && !doc.IsModified && doc.GetText() == before &&
                         left.Painted && right.Painted ? 0 : 1);
        };
        return app.Run(window);
    }
}
