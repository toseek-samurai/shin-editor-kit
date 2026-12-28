using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using EditorKit.Core;
using EditorKit.Wpf;

namespace EditorKit.WpfProbe;

internal static partial class Smoke
{
    private sealed class Composition(CodeEditor view) :
        TextComposition(InputManager.Current, view, "", TextCompositionAutoComplete.Off)
    {
        public void Preview(string value, bool start = false)
        {
            CompositionText = value;
            Route(start ? TextCompositionManager.TextInputStartEvent : TextCompositionManager.TextInputUpdateEvent);
        }

        public void Finish(string value)
        {
            CompositionText = "";
            Text = value;
            Route(TextCompositionManager.TextInputEvent);
        }

        private void Route(RoutedEvent routedEvent) =>
            view.RaiseEvent(new TextCompositionEventArgs(Keyboard.PrimaryDevice, this) { RoutedEvent = routedEvent });
    }

    private static async Task CheckCompositionAsync(Window window, CodeEditor view)
    {
        var doc = new EditorDocument("a\r\nb");
        view.Document = doc;
        view.SetSelections([new(new(0, 1)), new(new(1, 1))], 1);
        var input = new Composition(view);
        input.Preview("\u306b", true);
        Press(view, Key.Back);
        input.Preview("\u65e5\u672c");
        Press(view, Key.Enter);
        await Frame(window);
        Check(view.IsComposing && !doc.IsModified && doc.Version == 0, "Tentative input is view-local");
        input.Finish("\u65e5");
        Check(!view.IsComposing && doc.Version == 1 && doc.GetText() == "a\u65e5\r\nb\u65e5", "One composition edit");
        view.Undo();
        Check(!doc.IsModified && view.Selections.Length == 2, "Undo multi-caret composition");

        input = new(view);
        input.Preview("draft", true);
        input.Preview("");
        Check(!view.IsComposing, "Empty composition no longer owns editing keys");
        input.Finish("");
        Check(!view.IsComposing && !doc.IsModified, "Empty commit cancels preedit");
        input = new(view);
        input.Preview("draft", true);
        doc.Replace(default, default, "edit");
        input.Finish("late");
        Check(!view.IsComposing && doc.GetText() == "edita\r\nb", "Stale commit after peer edit");
        input = new(view);
        input.Preview("draft", true);
        view.Document = new("next");
        input.Preview("late");
        input.Finish("late");
        Check(!view.IsComposing && !view.Document.IsModified, "Stale commit after document switch");
        Type(view, "x");
        Check(view.Document.GetText() == "xnext", "Ordinary text after cancellation");
        Console.WriteLine("WPF composition: preview, cancel, stale events and multi-caret commit passed.");
    }

    private static async Task CheckScalingAsync(Window window, CodeEditor view)
    {
        var original = VisualTreeHelper.GetDpi(window);
        var document = new EditorDocument(new string('x', 32_768));
        view.Document = document;
        view.WrapLines = true;
        var caret = new TextPoint(0, 24_873);
        view.Select(caret, caret);
        await Frame(window);
        int top = view.PointAt(new Point(1, 11)).Column;
        Check(top > 0, "Initial wrapped viewport");
        try
        {
            foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0, 1.0 })
            {
                VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
                await Frame(window);
                Check(Math.Abs(VisualTreeHelper.GetDpi(view).PixelsPerDip - scale) < .01, "DPI propagation");
                Check(view.Caret == caret && HitCaret(view) && view.PointAt(new Point(1, 11)).Column == top,
                    "Wrapped position and hit testing survive DPI change");
                Check(view.CachedLines is > 0 and < 100, "Scaled viewport budget");
            }
            view.FontSize += 2;
            await Frame(window);
            Check(Math.Abs(view.PointAt(new Point(1, 11)).Column - top) < 96, "Zoom preserves the wrapped anchor");
            view.FontSize -= 2;
            Check(!document.IsModified, "Scaling does not edit text");
        }
        finally
        {
            VisualTreeHelper.SetRootDpi(window, original);
            view.WrapLines = false;
        }
        Console.WriteLine("WPF synthetic root DPI: 100%, 125%, 150%, 200% and zoom passed.");
    }
}
