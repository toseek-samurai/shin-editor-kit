using System.Windows.Forms.Integration;
using Avalonia;
using Avalonia.Themes.Fluent;
using Avalonia.Win32.Interoperability;
using EditorKit.Core;
using Forms = System.Windows.Forms;
using WpfEditor = EditorKit.Wpf.CodeEditor;
using AvaloniaEditor = EditorKit.Avalonia.CodeEditor;
using WpfInput = System.Windows.Input;
using AvaloniaInput = Avalonia.Input;

namespace EditorKit.WinForms;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        AppBuilder.Configure<global::Avalonia.Application>().UsePlatformDetect().SetupWithoutStarting();
        global::Avalonia.Application.Current!.Styles.Add(new FluentTheme());
        bool smoke = args.Contains("--smoke");
        using var form = new EditorForm(smoke);
        Forms.Application.Run(form);
        return form.Result;
    }

    private sealed class EditorForm : Form
    {
        protected override bool ShowWithoutActivation => smoke;
        private readonly bool smoke;
        public int Result { get; private set; }

        public EditorForm(bool smoke)
        {
            this.smoke = smoke;
            Text = "EditorKit  /  Windows Forms";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new System.Drawing.Size(1080, 620);
            MinimumSize = new System.Drawing.Size(700, 380);

            var document = SettingsSample.Create();
            var language = SettingsSample.Language();
            var left = new WpfEditor { Document = document, LanguageServices = language, FontSize = 16, TabSize = 2 };
            var right = new AvaloniaEditor { Document = document, Language = language, FontSize = 16, TabSize = 2 };
            var wpfHost = new ElementHost { Dock = DockStyle.Fill, Child = left };
            var avaloniaHost = new WinFormsAvaloniaControlHost { Dock = DockStyle.Fill, Content = right };
            var split = new SplitContainer { Dock = DockStyle.Fill, Width = 1080, SplitterDistance = 540 };
            split.Panel1.Controls.Add(wpfHost);
            split.Panel2.Controls.Add(avaloniaHost);
            split.Panel1.Controls.Add(Header("WPF   /   settings.json"));
            split.Panel2.Controls.Add(Header("Avalonia   /   settings.json"));
            Controls.Add(split);

            var status = new StatusStrip();
            var revision = new ToolStripStatusLabel("Revision 0");
            status.Items.Add(revision);
            Controls.Add(status);
            document.Changed += change => revision.Text = $"Revision {change.After.Version}   /   {change.After.LineCount} lines";
            if (smoke)
            {
                Result = 1;
                Shown += async (_, _) =>
                {
                    try
                    {
                        await CheckAsync(document, left, right);
                        Result = 0;
                    }
                    catch (Exception error) { Console.Error.WriteLine(error); }
                    finally { Close(); }
                };
            }
        }

        private static Label Header(string text) => new()
        {
            Text = text, Dock = DockStyle.Top, Height = 38, Padding = new Padding(12, 0, 0, 0),
            BackColor = System.Drawing.Color.FromArgb(32, 35, 43), ForeColor = System.Drawing.Color.White,
            TextAlign = System.Drawing.ContentAlignment.MiddleLeft
        };
    }

    private static async Task CheckAsync(EditorDocument doc, WpfEditor left, AvaloniaEditor right)
    {
        for (int i = 0; i < 250 && (left.Analysis is null || right.Analysis is null ||
            left.CachedLines == 0 || right.CachedLines == 0); i++) await Task.Delay(20);
        Check(left.Analysis?.Tokens.Length > 5 && right.Analysis?.Tokens.Length > 5, "Both providers");
        Check(left.CachedLines > 5 && right.CachedLines > 5, "Both views painted");
        var original = doc.GetText();
        left.Select(new(1, 11), new(1, 19));
        var composition = new WpfInput.TextComposition(WpfInput.InputManager.Current, left, "Daylight");
        left.RaiseEvent(new WpfInput.TextCompositionEventArgs(WpfInput.Keyboard.PrimaryDevice, composition)
            { RoutedEvent = WpfInput.TextCompositionManager.TextInputEvent });
        Check(right.Document!.GetLine(1).Contains("Daylight") && right.Caret == default, "WPF to Avalonia");
        right.Undo();
        Check(doc.GetText() == original, "Undo in Avalonia");
        right.SetSelections([new(new(1, 2)), new(new(2, 2))]);
        right.RaiseEvent(new AvaloniaInput.TextInputEventArgs
            { RoutedEvent = AvaloniaInput.InputElement.TextInputEvent, Text = " " });
        Check(left.Document!.GetLine(1).StartsWith("   ") && left.Document.GetLine(2).StartsWith("   "),
            "Avalonia to WPF");
        left.Undo();
        left.Redo();
        Check(right.Selections.Length == 2, "Selection history survived WinForms interop");
        left.Undo();
        Check(doc.GetText() == original && !doc.IsModified, "Undo in WPF");
        Console.WriteLine($"WinForms: WPF and Avalonia share edits, revisions and undo. Layouts: {left.CachedLines}/{right.CachedLines}.");
    }

    private static void Check(bool condition, string step)
    {
        if (!condition) throw new InvalidOperationException(step);
    }
}
