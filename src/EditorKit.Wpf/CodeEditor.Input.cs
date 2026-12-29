using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using EditorKit.Core;

namespace EditorKit.Wpf;

public sealed partial class CodeEditor
{
    private readonly ConditionalWeakTable<TextComposition, object> abandoned = new();
    private TextComposition? composing;
    private const ModifierKeys Shortcut = ModifierKeys.Control;
    private EditorLanguage? ActiveLanguage => LanguageServices;
    private bool AcceptsCommands => IsEnabled;

    /// <summary>A tentative text composition is active. Only the final TextInput edits the document.</summary>
    public bool IsComposing => composing is { CompositionText.Length: > 0 };

    private void CompositionUpdated(object sender, TextCompositionEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, this) || session is null || IsReadOnly || !IsEnabled ||
            abandoned.TryGetValue(e.TextComposition, out _)) return;
        var input = e.TextComposition;
        // Ordinary keys also start WPF compositions. Let WPF auto-complete them
        // and handle dead keys; never consume the start/update events.
        if (input.CompositionText.Length == 0 && composing != input) return;
        if (composing != input) CancelComposition();
        composing = input;
        ClosePopup();
        InvalidateVisual();
    }

    private void CancelComposition()
    {
        if (composing is null) return;
        // WPF can deliver a final routed event after a document switch. Do not
        // retain the old composition, its source, or its tentative text.
        abandoned.GetOrCreateValue(composing);
        composing = null;
        InvalidateVisual();
    }

    /// <summary>Replace the selection and reveal its active endpoint after loading.</summary>
    public void Select(TextPoint anchor, TextPoint caret)
    {
        session?.Select(anchor, caret);
        Reveal();
    }

    /// <summary>Set, clamp and normalize multiple selections in this view only.</summary>
    public void SetSelections(ReadOnlySpan<EditorSelection> ranges, int primaryIndex = 0)
    {
        session?.SetSelections(ranges, primaryIndex);
        Reveal();
    }

    /// <summary>Add a primary selection, merging overlapping ranges.</summary>
    public bool AddSelection(EditorSelection range)
    {
        if (session?.AddSelection(range) != true) return false;
        Reveal();
        return true;
    }

    /// <summary>Keep only the primary selection.</summary>
    public void ClearSecondarySelections()
    {
        session?.ClearSecondarySelections();
        Reveal();
    }

    /// <summary>Select one result from the current search.</summary>
    public void SelectMatch(int index)
    {
        if (matches is null) throw new InvalidOperationException("No search results for this view.");
        var (start, end) = matches[index];
        Select(start, end);
    }

    /// <summary>Make the current matches editable selections if the range count permits.</summary>
    public bool SelectAllMatches()
    {
        if (matches is null || session?.SelectAllMatches(matches) != true) return false;
        Reveal();
        return true;
    }

    /// <summary>Undo a shared edit from this view.</summary>
    public void Undo() { session?.Undo(); Reveal(); }

    /// <summary>Redo a shared edit from this view.</summary>
    public void Redo() { session?.Redo(); Reveal(); }

    /// <inheritdoc/>
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        InvalidateVisual();
    }

    /// <inheritdoc/>
    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        CancelComposition();
        ClosePopup();
        if (IsMouseCaptured) ReleaseMouseCapture();
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
    }

    /// <inheritdoc/>
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, this) || session is null) return;
        Focus();
        e.Handled = true;
        var position = e.GetPosition(this);
        var point = PointAt(position);
        if (ShowLineNumbers && position.X < Gutter)
        {
            if (position.X > Gutter - 18 && ToggleFold(point.Line)) return;
            var end = point.Line + 1 < session.Document.LineCount ? new TextPoint(point.Line + 1, 0) : session.Document.End;
            Select(new(point.Line, 0), end);
            return;
        }
        if (Keyboard.Modifiers == (ModifierKeys.Alt | ModifierKeys.Shift))
        {
            session.MoveTo(point);
            if (CaptureMouse()) columnOrigin = (position.X - TextLeft, RowAt(position.Y));
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Alt)
        {
            AddSelection(new(point));
            return;
        }
        if (e.ClickCount == 2) session.SelectWord(point);
        else
        {
            session.MoveTo(point, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
            CaptureMouse();
        }
        Reveal();
    }

    /// <inheritdoc/>
    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (!IsMouseCaptured || session is null) return;
        var p = e.GetPosition(this);
        if (p.Y < Top) vertical.Value = Math.Max(0, vertical.Value - LineHeight);
        else if (p.Y > height) vertical.Value = Math.Min(vertical.Maximum, vertical.Value + LineHeight);
        if (columnOrigin is { } origin) SelectColumns(origin, p);
        else session.MoveTo(PointAt(p), extend: true);
        Reveal();
    }

    /// <inheritdoc/>
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        columnOrigin = null;
        base.OnLostMouseCapture(e);
    }

    /// <inheritdoc/>
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!IsMouseCaptured) return;
        ReleaseMouseCapture();
        e.Handled = true;
    }

    /// <inheritdoc/>
    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var bar = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? horizontal : vertical;
        if (bar.Maximum <= 0) return;
        bar.Value = Math.Clamp(bar.Value - e.Delta / 120d * LineHeight * 3, 0, bar.Maximum);
        e.Handled = true;
    }

    /// <inheritdoc/>
    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        if (abandoned.TryGetValue(e.TextComposition, out _)) { e.Handled = true; return; }
        bool composition = IsComposing;
        if (composing == e.TextComposition)
        {
            composing = null;
            InvalidateVisual();
        }
        if (session is null || IsReadOnly || !IsEnabled || string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
        e.Handled = true;
        if (!AutoPairBrackets || composition || e.Text.Length != 1 || !session.TryTypeBracket(e.Text[0], Analysis))
            session.Insert(e.Text);
        Reveal();
        if (Selections.Length != 1 || e.Text.Length != 1) return;
        try
        {
            if (LanguageServices?.Completion?.IsTrigger(e.Text[0]) == true) ShowCompletions(isExplicit: false);
            else if (e.Text is "(" or "," && LanguageServices?.Signatures is not null) ShowSignatureHelp();
        }
        catch (Exception error) { ReportFailure(error); }
    }

    /// <inheritdoc/>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (session is null || visual.Count == 0 || !ReferenceEquals(e.OriginalSource, this) || IsComposing ||
            e.Key is Key.ImeProcessed or Key.DeadCharProcessed) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = e.KeyboardDevice.Modifiers;
        bool shift = modifiers.HasFlag(ModifierKeys.Shift);
        bool ctrl = modifiers.HasFlag(ModifierKeys.Control);
        if (modifiers == ModifierKeys.None && PopupKey(key) || SnippetKey(key, modifiers)) { e.Handled = true; return; }
        if (Keymap.Dispatch(this, key, modifiers) is { } handled)
        {
            e.Handled = handled;
            return;
        }
        if ((modifiers & ~(ModifierKeys.Control | ModifierKeys.Shift)) != 0) return;
        bool atEnd = false;
        switch (key)
        {
            case Key.Escape when Selections.Length > 1: session.ClearSecondarySelections(); break;
            case Key.Home when ctrl: session.MoveTo(default, shift); break;
            case Key.End when ctrl: session.MoveTo(session.Document.End, shift); break;
            case Key.Home or Key.End:
                atEnd = key == Key.End;
                var row = visual[CaretRow];
                session.MoveTo(new(row.Line, atEnd ? row.End : row.Start), shift);
                break;
            case Key.Left or Key.Right:
                if (ctrl) session.MoveWord(key == Key.Right, shift);
                else session.MoveHorizontal(key == Key.Right, shift);
                break;
            case Key.Up or Key.Down or Key.PageUp or Key.PageDown when !ctrl:
                int step = key is Key.Up or Key.Down ? 1 : Math.Max(1, (int)(height / LineHeight) - 1);
                int delta = key is Key.Up or Key.PageUp ? -step : step;
                if (!WrapLines && !visual.HasCollapsed) session.MoveVertical(delta, shift);
                else MoveVisual(delta, shift);
                break;
            case Key.Enter when !ctrl: session.InsertNewLine(); break;
            case Key.Tab when !ctrl && !IsReadOnly: session.Indent(shift, TabSize); break;
            case Key.Back when !ctrl && AutoPairBrackets && session.TryDeleteBracketPair(Analysis): break;
            case Key.Back or Key.Delete: session.Delete(key == Key.Back, byWord: ctrl); break;
            default: return;
        }
        e.Handled = true;
        Reveal(atEnd);
    }

    private void MoveVisual(int delta, bool extend)
    {
        var ranges = new EditorSelection[Selections.Length];
        for (int i = 0; i < ranges.Length; i++)
        {
            var range = Selections[i];
            int row = visual.IndexOf(range.Caret, trailing && i == PrimaryIndex);
            int target = Math.Clamp(row + delta, 0, visual.Count - 1);
            var source = visual[row];
            var dest = visual[target];
            var p = new TextPoint(dest.Line, Math.Min(dest.End, dest.Start + range.Caret.Column - source.Start));
            ranges[i] = new(extend ? range.Anchor : p, p);
        }
        session!.SetSelections(ranges, PrimaryIndex);
    }

    private void Transfer(Key key)
    {
        if (session is not { } view) return;
        var basis = view.Document.Snapshot;
        var ranges = view.Selections;
        try
        {
            if (key == Key.V)
            {
                if (IsReadOnly) return;
                var text = Clipboard.GetText();
                if (text.Length > 0 && Current() && view.TryPaste(text)) Reveal();
            }
            else
            {
                var text = view.CopyText();
                if (text.Length == 0) return;
                Clipboard.SetText(text);
                if (key == Key.X && Current()) { view.Insert(""); Reveal(); }
            }
        }
        catch (ExternalException) { } // A busy clipboard must not delete selected text.

        bool Current() => session == view && view.Document.Snapshot == basis && ranges == view.Selections;
    }
}
