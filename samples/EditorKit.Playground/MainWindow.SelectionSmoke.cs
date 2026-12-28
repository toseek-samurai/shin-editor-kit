using Avalonia;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    private async Task CheckSelectionsAsync(Action<string> save)
    {
        ActivateSample(samples[0]);
        ViewA.Focus();
        ViewB.ScrollToLine(0);
        TogglePin();
        var doc = current.Document;
        var before = doc.Snapshot;
        var command = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        ViewA.Select(new(8, 4), new(8, 4));
        Next();
        Check(ViewA.SelectedText == "radius", "Select word at caret");
        Next();
        await Until(() => ViewA.Selections.Length == 2, "Next literal occurrence");
        Press(ViewA, Key.L, command | KeyModifiers.Shift);
        await Until(() => ViewA.Selections.Length == 5, "Select all literal occurrences");
        Check(ViewB.Selections.Length == 1, "Selections belong to one view");
        await Task.Delay(100);
        save("multi-select");
        Type(ViewA, "distance");
        Check(doc.Version == before.Version + 1 && !doc.GetText().Contains("radius") &&
              ViewB.Document!.Snapshot == before, "Multi-caret replace, pinned peer");
        Check(ViewA.Selections.All(s => s.IsEmpty && s.Caret.Column >= 8) &&
              PositionLabel.Text == "5 cursors", "Five visible insertion points");
        save("multi-insert");
        Press(ViewA, Key.Z, command);
        Check(ViewA.Selections.Length == 5 && ViewA.SelectedText == "radius" &&
              doc.GetText() == before.GetText(), "Undo restores selection set");
        Press(ViewA, Key.Escape);
        Check(ViewA.Selections.Length == 1 && ViewA.SelectedText == "radius", "Keep primary");
        Press(ViewA, Key.Escape);
        Check(ViewA.SelectedText.Length == 0, "Collapse primary");
        TogglePin();

        OpenSearch(false);
        FindBox.Text = "NUMBER";
        await FinishSearchAsync();
        Check(SelectMatchesButton.IsEnabled, "Case-insensitive find results can become selections");
        SelectSearchResults();
        Check(!FindBar.IsVisible && ViewA.Selections.Length > 4 && ViewA.SelectedText == "number",
            "Convert exact Find results to ranges");
        ViewA.Select(new(8, 2), new(8, 2));
        Press(ViewA, Key.Down, command | KeyModifiers.Alt);
        Press(ViewA, Key.Down, command | KeyModifiers.Alt);
        Check(ViewA.Selections.Length == 3 && ViewA.Caret == new TextPoint(10, 2), "Stack cursors below");
        Press(ViewA, Key.Right, KeyModifiers.Shift);
        Check(ViewA.Selections.All(s => s.End.Column == 3 && s.Start.Column == 2), "Shift extends all ranges");
        Press(ViewA, Key.Left);
        var request = new TextInputMethodClientRequestedEventArgs
        {
            RoutedEvent = TextInputMethodClientRequestedEvent
        };
        ViewA.RaiseEvent(request);
        var client = request.Client ?? throw new InvalidOperationException("Missing IME client");
        Check(!client.SupportsSurroundingText && client.SurroundingText.Length == 0,
            "Multiple ranges have no single IME paragraph");
        var revision = doc.Version;
        client.SetPreeditText("\u65e5");
        Check(doc.Version == revision, "Multi-caret composition is tentative");
        Type(ViewA, "\u65e5");
        Check(doc.Version == revision + 1 && doc.GetText().Count(c => c == '\u65e5') == 3,
            "Commit IME text at each caret");
        ViewB.Undo();
        Check(ViewA.Selections.Length == 3 && doc.GetText() == before.GetText(), "Undo from peer");

        Point Local(int line, int column)
        {
            ViewA.Select(new(line, column), new(line, column));
            return ViewA.TranslatePoint(ViewA.CaretRect.Center, this)!.Value;
        }

        var end = Local(10, 5);
        var second = Local(9, 2);
        var start = Local(8, 2);
        Gesture(second, second, KeyModifiers.Alt);
        Check(ViewA.Selections.Length == 2 && ViewA.Caret == new TextPoint(9, 2), "Alt-click adds a cursor");
        Gesture(second, second, KeyModifiers.Alt);
        Check(ViewA.Selections.Length == 1 && ViewA.Caret.Line == 8, "Alt-click removes a cursor");
        Gesture(start, end, KeyModifiers.Alt | KeyModifiers.Shift);
        Check(ViewA.Selections.Length == 3 && ViewA.Selections.All(s => s.Start.Column == 2 && s.End.Column == 5),
            "Rectangular mouse selection");
        Gesture(start, start, KeyModifiers.None);
        Check(ViewA.Selections.Length == 1, "Plain click returns to a single caret");
        ViewA.Select(new(8, 0), new(11, 0));
        Press(ViewA, Key.I, KeyModifiers.Alt | KeyModifiers.Shift);
        Check(ViewA.Selections.Length == 3 &&
              ViewA.Selections.All(s => s.Caret.Column == doc.GetLineLength(s.Caret.Line)), "Split to line ends");
        ViewA.Select(new(8, 2), new(8, 8));
        var pendingSelection = ViewA.SelectAllOccurrencesAsync();
        ViewA.Select(default, default);
        await pendingSelection;
        Check(ViewA.Caret == default && ViewA.Selections.Length == 1, "A late search cannot replace a newer range");

        ActivateSample(samples[1]);
        await Until(() => ViewA.Analysis is not null, "Analyze folding fixture");
        Check(ViewA.ToggleFold(4), "Fold before adding a selection");
        ViewA.SetSelections([new(new TextPoint(0, 1)), new(new TextPoint(6, 2))]);
        ViewA.ShowCompletions();
        Check(!CompleteButton.IsEnabled && !ViewA.IsCompletionOpen && !ViewA.ToggleFold(4) &&
              ViewA.VisualLineCount == current.Document.LineCount, "No hidden edits or single-caret completion");
        ViewA.Select(default, default);

        ActivateSample(samples[4]);
        var log = current.Document;
        ViewA.SetSelections(Enumerable.Range(0, EditorSession.MaximumSelections)
            .Select(i => new EditorSelection(new TextPoint(i * 10, 2))).ToArray(), 9000);
        Type(ViewA, "!");
        await Task.Delay(100);
        Check(ViewA.CachedLines is > 0 and < 100 && ViewA.FirstVisibleLine > 89_900 &&
              ViewA.Selections.Length == EditorSession.MaximumSelections, "Viewport-bounded multi-caret drawing");
        Console.WriteLine($"10,000 carets: {ViewA.CachedLines} retained rows, {ViewA.LastDrawMilliseconds:F2} ms CPU draw");
        ViewA.Undo();
        Check(!log.IsModified && ViewA.PrimaryIndex == 9000, "Large batch undone");
        ViewA.WrapLines = true;
        Press(ViewA, Key.Down);
        Check(ViewA.CachedLines < 100 && ViewA.Selections.Length == EditorSession.MaximumSelections,
            "Visual row movement keeps offscreen layouts bounded");
        ViewA.WrapLines = false;
        ViewA.Select(default, default);

        void Next()
        {
            if (OperatingSystem.IsMacOS()) Press(ViewA, Key.G, KeyModifiers.Control);
            else Press(ViewA, Key.J, KeyModifiers.Alt);
        }
    }

    void Gesture(Point startPoint, Point endPoint, KeyModifiers keys)
    {
        using var mouse = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, true);
        var down = new PointerPointProperties(RawInputModifiers.LeftMouseButton, PointerUpdateKind.LeftButtonPressed);
        ViewA.RaiseEvent(new PointerPressedEventArgs(ViewA, mouse, this, startPoint, 0, down, keys));
        if (startPoint != endPoint)
            ViewA.RaiseEvent(new PointerEventArgs(PointerMovedEvent, ViewA, mouse, this,
                endPoint, 1, down, keys));
        var up = new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.LeftButtonReleased);
        ViewA.RaiseEvent(new PointerReleasedEventArgs(ViewA, mouse, this, endPoint, 2, up, keys, MouseButton.Left));
    }
}
