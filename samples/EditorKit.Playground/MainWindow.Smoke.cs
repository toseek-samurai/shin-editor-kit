using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using EditorKit.Avalonia;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    // A native launch can receive keyboard focus before the first frame. Never
    // mix workstation input into the synthetic document or its screenshots.
    private static RoutedEventArgs? scriptedInput;

    internal void PrepareAutomation()
    {
        ShowActivated = false;
        AddHandler(KeyDownEvent, Filter, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, Filter, RoutingStrategies.Tunnel);
        static void Filter(object? sender, RoutedEventArgs args)
        {
            if (args != scriptedInput) args.Handled = true;
        }
    }

    private static void SendInput(InputElement view, RoutedEventArgs args)
    {
        scriptedInput = args;
        try { view.RaiseEvent(args); }
        finally { scriptedInput = null; }
    }

    internal async Task<int> RunSmokeAsync()
    {
        var path = Path.Combine("artifacts", "smoke", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", System.Globalization.CultureInfo.InvariantCulture));
        Directory.CreateDirectory(path);
        Console.WriteLine(Path.GetFullPath(path));
        try
        {
            await Task.Delay(400);
            Check(ViewA.Bounds.Width > 250 && ViewB.Bounds.Width > 250, "Both panes arranged");
            Check(ViewA.CachedLines > 10 && ViewB.CachedLines > 10, "Both views rendered");
            Check(ViewA.FirstVisibleLine == 0 && ViewB.FirstVisibleLine > 0, "Independent viewports");
            Save("split");
            // Export the same mark used by the running application for the package gallery.
            using (var mark = new RenderTargetBitmap(new PixelSize(128, 128)))
            {
                mark.Render(ProductMark);
                mark.Save(Path.Combine(path, "shin-editorkit.png"), PngBitmapEncoderOptions.Default);
            }
            var source = current.Document.GetText();
            ViewA.Focus();
            var cached = ViewA.CachedLines;
            ViewA.Select(new(1, 7), new(1, 11));
            Type(ViewA, "value");
            Check(ViewA.CachedLines >= cached - 1, "Typing keeps unchanged layouts");
            Check(ViewB.Document!.GetLine(1).StartsWith("export value"), "Shared replacement");
            ViewB.Focus();
            ViewB.Undo();
            Check(current.Document.GetText() == source, "Cross-view undo");
            ViewA.Redo();
            Check(current.Document.GetLine(1).StartsWith("export value"), "Cross-view redo");
            ViewA.Undo();

            ViewA.Focus();
            ViewB.ScrollToLine(0);
            var pinned = current.Document.Snapshot;
            TogglePin();
            ViewA.Select(new(1, 0), new(5, 0));
            Press(ViewA, Key.Tab);
            Check(current.Document.Version == pinned.Version + 1 && current.Document.IsModified,
                "Block indentation is one revision");
            Check(current.Document.GetLine(1).StartsWith("    export"), "Tab indents a block");
            Check(ViewB.Document!.Snapshot == pinned && ViewB.Document.IsReadOnly, "Pinned view preserved the snapshot");
            Type(ViewB, "ignored");
            ViewB.Undo();
            Check(ViewB.Document.Snapshot == pinned && ViewB.Document.GetText() == source, "Read-only input");
            await Task.Delay(120);
            Save("pinned");
            ViewA.Undo();
            Check(!current.Document.IsModified && current.Document.GetText() == source, "Single undo restores block");
            ViewA.Select(default, default);
            Type(ViewA, "\n");
            TogglePin();
            Check(ViewB.Document == current.Document && ViewB.Document.LineCount == pinned.LineCount + 1,
                "Unpin rejoins current revision");
            ViewB.Undo();

            await CheckFindAndWrapAsync(Save);
            await CheckLanguageAsync(Save);
            await CheckDiagnosticsAsync(Save);
            await CheckServicesAsync(Save);
            if (serverFiles.Count > 0) await CheckServerAsync(Save);
            await CheckSelectionsAsync(Save);

            ActivateSample(samples[3]);
            Type(ViewA, "draft");
            Press(ViewA, Key.Back);
            Check(current.Document.GetText() == "draf", "Backspace through keyboard routing");
            ViewB.Undo();
            ActivateSample(samples[1]);
            Type(ViewA, " ");
            ActivateSample(samples[3]);
            Check(current.Document.GetText() == "draft", "Returning to a draft keeps its edits");
            Check(current.Document.CanUndo && current.Document.CanRedo, "Draft retained its undo and redo branches");
            ViewA.Redo();
            Check(current.Document.GetText() == "draf" && samples[1].Document.GetLine(0) == " {",
                "Redo applies only to the active document");

            ActivateSample(samples[2]);
            CheckInputAndAutomation();
            ViewA.Select(new(0, 0), new(3, 5));
            ToggleTheme();
            Width = 1024;
            Height = 640;
            await Task.Delay(250);
            Save("unicode-light");
            ToggleTheme();

            ActivateSample(samples[4]);
            ViewA.ScrollToLine(90_000);
            await Task.Delay(200);
            Check(current.Document.LineCount == 100_000 && ViewA.FirstVisibleLine >= 89_999, "100k scroll");
            Check(ViewA.CachedLines is > 0 and < 100 && ViewB.CachedLines is > 0 and < 100, "Bounded layouts");
            Check(Math.Abs(ViewB.FirstVisibleLine - 49_999) <= 1, "Other view did not scroll");
            Save("stress");
            Console.WriteLine($"100k rows: layouts {ViewA.CachedLines} + {ViewB.CachedLines}");
            ViewA.WrapLines = true;
            ViewA.ScrollToLine(90_000);
            await Task.Delay(100);
            Check(ViewA.FirstVisibleLine == 90_000 && ViewA.CachedLines is > 0 and < 100,
                "Wrap index keeps the logical scroll position");
            Check(ViewB.FirstVisibleLine == 49_999, "Wrap does not move another view");
            ViewA.WrapLines = false;

            ActivateSample(samples[5]);
            var last = current.Document.End;
            Check(last.Column == 1_048_576, "1 MiB fixture");
            var longLineInput = InputClient();
            Check(!longLineInput.SupportsSurroundingText && longLineInput.SurroundingText.Length == 0,
                "Minified input does not expose a megabyte to IME");
            ViewA.Select(last, last);
            Type(ViewA, "!");
            await Task.Delay(160);
            Check(ViewA.CaretRect.X > 0 && ViewA.CaretRect.X < ViewA.Bounds.Width, "Long-line caret revealed");
            Check(ViewA.PointAt(ViewA.CaretRect.Position) == current.Document.End, "Long-line hit testing");
            var otherSize = ViewB.FontSize;
            ViewA.FontSize = 21;
            await Task.Delay(150);
            Check(ViewB.FontSize.Equals(otherSize) && ViewA.CaretRect.X > 0 && ViewA.CaretRect.X < ViewA.Bounds.Width,
                "Independent zoom keeps the long-line caret in view");
            ViewA.FontSize = 15;
            Check(ViewB.Caret == default, "Independent carets");
            ViewB.Undo();
            Check(current.Document.End == last, "Long-line undo");
            ViewA.WrapLines = true;
            ViewA.Select(last, last);
            await Task.Delay(120);
            Check(ViewA.VisualLineCount > 10_000 && ViewA.CachedLines is > 0 and < 100,
                "Minified line wraps without one layout per row");
            Check(ViewA.PointAt(ViewA.CaretRect.Position) == last, "Wrapped long-line hit testing");
            ViewA.WrapLines = false;
            ToggleSplit();
            ActivateSample(samples[0]);
            await Task.Delay(200);
            Check(ViewA.Bounds.Width > 700 && !PaneB.IsVisible, "Single pane expanded");
            Check(current.Document.GetText() == source, "Example state preserved");
            ViewA.Focus();
            ViewA.Keymap.Bind(Key.F4, KeyModifiers.None, EditorCommand.SelectAll);
            var old = ViewA.Keymap.Register(Key.F4, KeyModifiers.None, () => throw new InvalidOperationException());
            int invoked = 0;
            using (ViewA.Keymap.Register(Key.F4, KeyModifiers.None, () => ++invoked == 1))
            {
                old.Dispose();
                Press(ViewA, Key.F4);
                Check(invoked == 1, "Temporary binding owns the gesture");
            }
            Press(ViewA, Key.F4);
            Check(ViewA.SelectedText == source, "Restored binding");
            ViewA.Keymap.Unbind(Key.F4, KeyModifiers.None);
            ViewA.Select(new(1, 3), new(1, 3));
            Press(ViewA, Key.F4);
            Check(ViewA.SelectedText == "", "Unbound gesture");
            var family = ViewA.FontFamily;
            ViewA.FontFamily = new global::Avalonia.Media.FontFamily("monospace");
            ViewA.Palette = EditorPalette.Dark with { Paper = EditorPalette.Light.Paper };
            await Task.Delay(90);
            Check(ViewB.Palette is null && ViewA.PointAt(ViewA.CaretRect.Center) == ViewA.Caret,
                "Per-view font and colors keep the caret aligned");
            var corner = ViewA.CaretRect.Center;
            ViewA.Select(new(3, 5), new(3, 5));
            Check(ViewA.SelectRectangle(ViewA.CaretRect.Center, corner) && ViewA.Selections.Length == 3 &&
                ViewA.PrimaryIndex == 0, "Reverse column selection");
            ViewA.Palette = null;
            ViewA.FontFamily = family;
            ViewA.Select(default, default);
            Save("single");
            await CheckComposerAsync(path);
            Console.WriteLine("EditorKit native smoke passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            Save("failure");
            return 1;
        }

        void Save(string name)
        {
            UpdateMetrics();
            UpdateLayout();
            using var image = new RenderTargetBitmap(PixelSize.FromSize(Bounds.Size, 1));
            image.Render(this);
            image.Save(Path.Combine(path, name + ".png"), PngBitmapEncoderOptions.Default);
        }
    }

    private async Task CheckFindAndWrapAsync(Action<string> save)
    {
        var doc = current.Document;
        ViewA.Focus();
        ViewA.Select(default, default);
        ViewB.ScrollToLine(0);
        TogglePin();
        var before = doc.Snapshot;
        OpenSearch(false);
        PatternButton.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(global::Avalonia.Controls.Button.ClickEvent));
        FindBox.Text = "[";
        await FinishSearchAsync();
        Check(ViewA.Matches is null && MatchCount.Text == "Invalid pattern" && !ReplaceAllButton.IsEnabled,
            "Invalid regex cannot enable replacement");
        FindBox.Text = "rad[iu]+s";
        await FinishSearchAsync();
        Check(ViewA.Matches?.Count == 5 && ViewA.SelectedText == "radius", "Variable-width regex match");
        PatternButton.RaiseEvent(new global::Avalonia.Interactivity.RoutedEventArgs(global::Avalonia.Controls.Button.ClickEvent));
        FindBox.Text = "radius";
        ReplaceBox.Text = "distance";
        await FinishSearchAsync();
        Check(ViewA.SelectedText == "radius" && ViewA.Matches?.Count == 5, "Search selects first result");
        NextMatch(backwards: true);
        Check(ViewA.Caret.Line > 30, "Search wraps backward");
        NextMatch();
        ReplaceMatches(all: true);
        await FinishSearchAsync();
        Check(doc.Version == before.Version + 1 && !doc.GetText().Contains("radius"), "Replace all");
        Check(ViewB.Document!.Snapshot == before && ViewB.Document.GetText().Contains("radius"), "No pinned writes");
        ViewA.Undo();
        Check(!doc.IsModified && doc.GetText() == before.GetText(), "Undo all replacements");
        FindBox.Text = "body";
        ViewB.Focus();
        await FinishSearchAsync();
        Check(ViewA.Matches is null && ViewB.Matches?.Snapshot == before && !ReplaceBox.IsEnabled &&
              !ReplaceAllButton.IsEnabled, "Search follows pinned view and cancels stale requests");
        ViewA.Focus();
        TogglePin();
        CloseSearch();
        Check(ViewA.Matches is null && ViewB.Matches is null, "Search closes cleanly");

        ActivateSample(samples[3]);
        ViewA.Focus();
        ViewA.Select(default, default);
        Type(ViewA, string.Concat(Enumerable.Repeat("function orbit() { return radius; } ", 18)) + "\nend");
        ViewA.WrapLines = true;
        ViewA.Select(new(0, 5), new(0, 5));
        Press(ViewA, Key.Down);
        var point = ViewA.Caret;
        Check(point.Line == 0 && point.Column > 5 && ViewB.VisualLineCount == 2, "Down follows a visual row");
        Check(ViewA.PointAt(ViewA.CaretRect.Position) == point, "Hit testing in a continuation");
        Press(ViewA, Key.Home);
        Check(ViewA.Caret.Column == point.Column - 5, "Home on a continuation");
        Press(ViewA, Key.End);
        Check(ViewA.Caret.Column > point.Column && ViewA.PointAt(ViewA.CaretRect.Position) == ViewA.Caret,
            "End stays on the visual row");
        ViewA.ShowLineNumbers = false;
        ViewA.Select(default, default);
        Type(ViewA, "prefix ");
        ViewA.Undo();
        ViewA.ShowLineNumbers = true;
        OpenSearch(true);
        FindBox.Text = "radius";
        ReplaceBox.Text = "distance";
        await FinishSearchAsync();
        Check(ViewA.Matches?.Count == 18, "Find on wrapped rows");
        ReplaceMatches(all: false);
        await FinishSearchAsync();
        Check(ViewA.Matches?.Count == 17 && ViewA.SelectedText == "radius", "Replace and advance");
        await Task.Delay(120);
        save("find-wrap");
        CloseSearch();
        ViewA.Undo();
        ViewA.Undo();
        Check(current.Document.Length == 0, "Search and wrap did not add history");
        ViewA.WrapLines = false;

        Type(ViewA, string.Concat(Enumerable.Repeat("A\u0301 \uD83D\uDC69\u200D\uD83D\uDCBB 東京\t", 32)));
        ViewA.WrapLines = true;
        Check(ViewA.VisualLineCount > 1, "Shaped Unicode wraps");
        ViewA.Select(default, default);
        Press(ViewA, Key.Down);
        Check(ViewA.Caret.Column > 0 && ViewA.PointAt(ViewA.CaretRect.Position) == ViewA.Caret,
            "Wrapped Unicode hit test");
        ViewA.WrapLines = false;
        ViewA.Undo();
    }

    private TextInputMethodClient InputClient()
    {
        var request = new TextInputMethodClientRequestedEventArgs { RoutedEvent = TextInputMethodClientRequestedEvent };
        ViewA.RaiseEvent(request);
        return request.Client ?? throw new InvalidOperationException("IME client missing");
    }

    private void CheckInputAndAutomation()
    {
        var point = new TextPoint(3, 3);
        ViewA.Select(point, point);
        var caret = ViewA.CaretRect;
        Check(ViewA.PointAt(caret.Position) == point, "Cyrillic caret hit testing");
        var client = InputClient();
        var value = ControlAutomationPeer.CreatePeerForElement(ViewA) as IValueProvider
            ?? throw new InvalidOperationException("Missing Avalonia Value provider");
        var original = current.Document.GetText();
        Check(client.SupportsSurroundingText && client.SurroundingText == current.Document.GetLine(point.Line),
            "Current IME paragraph");
        client.Selection = new TextSelection(0, 3);
        Check(ViewA.SelectedText == client.SurroundingText[..3], "IME relative selection");
        ViewA.Select(point, point);
        client.SetPreeditText("\u65e5\u672c", 0);
        value.SetValue("ignored");
        Check(value.Value == original && current.Document.Version == 0, "Automation cannot see or replace preedit");
        var startX = client.CursorRectangle.X;
        client.SetPreeditText("\u65e5\u672c", 1);
        Check(client.CursorRectangle.X > startX, "IME candidate position follows the composing cursor");
        double oldSize = ViewA.FontSize;
        double advance = client.CursorRectangle.X - ViewA.CaretRect.X;
        ViewA.FontSize = oldSize * 1.5;
        Check(ViewA.IsComposing && client.CursorRectangle.X - ViewA.CaretRect.X > advance,
            "IME cursor offset follows font metrics");
        ViewA.FontSize = oldSize;
        Press(ViewA, Key.Back);
        Check(ViewA.IsComposing && ViewA.Caret == point, "IME owns uncommitted keys");
        Check(current.Document.Version == 0, "Preedit is not a document edit");
        client.SetPreeditText(null);
        Type(ViewA, "\u65e5");
        Check(current.Document.Version == 1, "Composition commit is one edit");
        ViewA.Undo();
        int resets = 0;
        client.ResetRequested += (_, _) => resets++;
        client.SetPreeditText("tentative");
        ViewB.Select(default, default);
        Type(ViewB, " ");
        Check(!ViewA.IsComposing && resets == 1, "A peer edit cancels tentative input");
        ViewB.Undo();
        ViewA.Document = EditorDocument.ReadOnly(current.Document.Snapshot);
        value.SetValue("ignored");
        Check(value.IsReadOnly && value.Value == original, "Automation respects a pinned document");
        client.SetPreeditText("obsolete");
        Check(!ViewA.IsComposing && client.SurroundingText.Length == 0, "Old client cannot reach a pinned document");
        ViewA.Document = current.Document;
        Check(!value.IsReadOnly, "Automation follows the active document");
        client.Selection = new TextSelection(1, 3);
        Check(ViewA.Caret == default && ViewA.Selections.Length == 1, "Stale client ignored after reattachment");
        Console.WriteLine("Avalonia IME: candidate offset, zoom, composition cancellation, automation and pins passed.");
    }

    private async Task FinishSearchAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await searchTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static void Press(CodeEditor view, Key key, KeyModifiers modifiers = KeyModifiers.None) =>
        SendInput(view, new KeyEventArgs
        {
            RoutedEvent = KeyDownEvent, Key = key, KeyModifiers = modifiers
        });

    private static void Type(CodeEditor view, string text) =>
        SendInput(view, new TextInputEventArgs { RoutedEvent = TextInputEvent, Text = text });

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
