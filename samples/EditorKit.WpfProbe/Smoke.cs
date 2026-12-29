using System.IO;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EditorKit.Core;
using EditorKit.Wpf;

namespace EditorKit.WpfProbe;

internal static partial class Smoke
{
    public static async Task CheckAsync(Window window, Grid host, CodeEditor left, CodeEditor right, CheckBox dark)
    {
        var doc = left.Document!;
        var original = doc.GetText();
        await Until(() => left.Analysis is not null && right.Analysis is not null, "Initial analysis");
        Check(left.Analysis!.Diagnostics.IsEmpty && left.Analysis.Tokens.Length > 5, "Language provider");
        await Frame(window);
        Check(left.CachedLines > 5 && right.CachedLines > 5, "Both panes painted");

        left.Keymap.Bind(Key.F4, ModifierKeys.None, EditorCommand.SelectAll);
        Press(left, Key.F4);
        Check(left.SelectedText == original && right.SelectedText == "", "Independent keymaps");
        left.Keymap.Unbind(Key.F4, ModifierKeys.None);
        var family = left.FontFamily;
        left.FontFamily = new FontFamily("Courier New");
        left.Palette = EditorPalette.Dark with { Accent = Brushes.Orange };
        left.Select(new(1, 3), new(1, 3));
        await Frame(window);
        Check(right.Palette is null && HitCaret(left), "Per-view font, palette and hit test");
        var corner = left.CaretRect.TopLeft;
        left.Select(new(3, 5), new(3, 5));
        Check(left.SelectRectangle(corner, left.CaretRect.TopLeft) && left.Selections.Length == 3 &&
            left.Selections.All(r => r.Start.Column == 3 && r.End.Column == 5), "Shaped column selection");
        left.Palette = null;
        left.FontFamily = family;
        left.Select(new(1, 11), new(1, 19));
        Check(left.SelectedText == "Moonrise", "Selected text");
        Type(left, "Daylight");
        Check(right.Document!.GetLine(1).Contains("Daylight") && right.Caret == default, "Shared edit");
        right.Undo();
        Check(original == doc.GetText(), "Cross-view undo");
        left.SetSelections([new(new(1, 2)), new(new(2, 2))], 1);
        long version = doc.Version;
        Press(left, Key.Tab);
        Check(doc.Version == version + 1 && doc.GetLine(1).StartsWith("    ") && doc.GetLine(2).StartsWith("    "),
            "Routed multi-caret indentation");
        left.Undo();
        Check(left.Selections.Length == 2 && original == doc.GetText(), "Selection history");
        left.Matches = SearchResults.Find(doc.Snapshot, "mode");
        Check(left.SelectAllMatches() && left.SelectedText == "mode", "Search");

        int start = doc.GetLine(2).IndexOf("dark", StringComparison.Ordinal);
        left.Select(new(2, start), new(2, start + 4));
        Type(left, "l");
        await Until(() => left.IsCompletionOpen && left.Analysis is not null && right.Analysis is not null, "Typed completion");
        await Frame(window);
        Save(window, "wpf-completion");
        Press(left, Key.Enter);
        Check(doc.GetLine(2).Contains("\"light\"") && left.Matches is null, "Completion and stale search");
        left.Undo();
        left.Undo();
        left.Select(new(2, start), new(2, start + 4));
        Type(left, "Dark");
        await Until(() => left.Analysis?.Diagnostics.Any(d => d.Fix is not null) == true, "Diagnostic");
        Press(left, Key.F8);
        Check(left.IsQuickFixOpen, "Propose correction");
        Press(left, Key.Enter);
        Check(doc.GetText() == original, "Accept correction");
        left.Undo();
        left.Undo();
        await Until(() => left.Analysis?.Diagnostics.IsEmpty == true, "Restore valid JSON");
        Check(left.ToggleFold(4) && left.VisualLineCount < right.VisualLineCount, "Independent folding");
        left.Select(new(6, 0), new(6, 0));
        Check(left.VisualLineCount == right.VisualLineCount, "Reveal folded location");
        var saved = doc.Snapshot;
        right.Document = EditorDocument.ReadOnly(saved);
        var peer = UIElementAutomationPeer.CreatePeerForElement(right)!;
        var provider = (IValueProvider)peer.GetPattern(PatternInterface.Value)!;
        Check(provider.IsReadOnly && provider.Value == original, "Pinned automation value");
        Type(right, "ignored");
        Press(right, Key.Delete);
        Type(left, " ");
        Check(right.Document.Snapshot == saved && doc.GetText() != original, "Pinned view rejects input");
        left.Undo();
        right.Document = doc;
        Check(!doc.IsModified, "Restored fixture");
        Console.WriteLine("WPF: shared editing, completion, quick fix, folds, automation and pins passed.");

        left.LanguageServices = null;
        await CheckCompositionAsync(window, left);
        await CheckScalingAsync(window, left);
        await CheckAutomationAsync(window, left);
        left.Document = new("A\u0301bc  \u041a\u0438\u0457\u0432 \U0001f680\r\nsecond");
        Press(left, Key.Right);
        Check(left.Caret == new TextPoint(0, 2), "Combining character");
        left.Select(new(0, 9), new(0, 9));
        Check(HitCaret(left), "Unicode hit testing");
        left.Document = new(new string('a', 1 << 20));
        left.Select(left.Document.End, left.Document.End);
        await Frame(window);
        Check(left.CachedLines == 1 && left.CaretRect.Right < left.ActualWidth && HitCaret(left), "Long-line viewport");
        left.WrapLines = true;
        await Frame(window);
        Check(left.VisualLineCount > 10_000 && left.CachedLines < 80, "Bounded wrapping");
        left.WrapLines = false;
        left.Document = new(string.Join('\n', Enumerable.Repeat("small line", 100_000)));
        int peak = 0;
        for (int i = 0; i < 25; i++)
        {
            left.ScrollToLine(i * 4000);
            await Frame(window);
            peak = Math.Max(peak, left.CachedLines);
        }
        Check(peak is > 5 and < 80 && left.FirstVisibleLine == 96_000, "Bounded row cache");
        Console.WriteLine($"WPF: 100k lines, {peak} peak layouts; long lines, wrap and Unicode passed.");

        var stalled = new PausedAnalyzer();
        left.LanguageServices = new(stalled);
        await stalled.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Children.Remove(left);
        await Until(() => left.Selections.IsEmpty && left.CachedLines == 0, "Unload releases session and layouts");
        Check(stalled.Token.IsCancellationRequested, "Unload cancels work");
        left.Document = doc;
        left.LanguageServices = right.LanguageServices;
        host.Children.Add(left);
        stalled.Release.SetResult();
        await Until(() => left.Analysis?.Tokens.Length > 5, "Reattach after late publication");
        Check(left.Analysis!.Diagnostics.IsEmpty, "No stale report");
        dark.IsChecked = false;
        Check(!left.IsDarkTheme && !right.IsDarkTheme, "Both themes changed");
        left.FontSize = 15;
        right.Select(new(4, 2), new(8, 3));
        await Frame(window);
        Save(window, "wpf-views");
        await CheckLifetimeAsync(host, doc);
        Console.WriteLine("WPF native smoke passed.");
    }

    private static async Task CheckLifetimeAsync(Grid host, EditorDocument document)
    {
        var released = new List<WeakReference>(100);
        for (int i = 0; i < 100; i++)
        {
            var temporary = new CodeEditor { Document = document };
            released.Add(new WeakReference(temporary));
            host.Children.Add(temporary);
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            Check(!temporary.Selections.IsEmpty, "Transient view attached");
            host.Children.Remove(temporary);
            await Dispatcher.Yield(DispatcherPriority.ContextIdle);
            Check(temporary.Selections.IsEmpty && temporary.CachedLines == 0, "Transient view detached");
        }

        // The long-lived document must not retain unloaded views. A dispatcher or
        // the last async frame may still have a reference to the most recent one.
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        int retained = released.Count(view => view.IsAlive);
        Console.WriteLine($"WPF: {retained} of {released.Count} detached views retained.");
        Check(retained <= 2, "Detached views accumulated");
        GC.KeepAlive(document);
    }

    private static void Save(Window window, string file)
    {
        var surface = (FrameworkElement)window.Content;
        var image = new RenderTargetBitmap((int)surface.ActualWidth, (int)surface.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        image.Render(surface);
        var directory = Path.Combine("artifacts", "smoke");
        Directory.CreateDirectory(directory);
        using var output = File.Create(Path.Combine(directory, file + ".png"));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(image));
        encoder.Save(output);
    }

    private static bool HitCaret(CodeEditor view) =>
        view.PointAt(new Point(view.CaretRect.X + .1, view.CaretRect.Y + 2)) == view.Caret;

    private static void Type(CodeEditor view, string text)
    {
        var device = Keyboard.PrimaryDevice;
        var composition = new TextComposition(InputManager.Current, view, text);
        view.RaiseEvent(new TextCompositionEventArgs(device, composition) { RoutedEvent = TextCompositionManager.TextInputEvent });
    }

    private static void Press(CodeEditor view, Key key) =>
        view.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(view), 0, key)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent });

    private static async Task Frame(Window window) =>
        await window.Dispatcher.InvokeAsync(window.UpdateLayout, DispatcherPriority.ApplicationIdle);

    private static async Task Until(Func<bool> condition, string step)
    {
        for (int i = 0; i < 250 && !condition(); i++) await Task.Delay(20);
        Check(condition(), step);
    }

    private static void Check(bool condition, string step)
    {
        if (!condition) throw new InvalidOperationException(step);
    }

    private sealed class PausedAnalyzer : ILanguageAnalyzer
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken Token { get; private set; }

        public async ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            Started.SetResult();
            await Release.Task;
            return new() { Diagnostics = [new(default, "Stale")] };
        }
    }
}
