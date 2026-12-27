using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;

namespace EditorKit.Avalonia;

public sealed partial class CodeEditor
{
    private static readonly KeyModifiers Shortcut = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
    private static readonly KeyModifiers WordModifier = OperatingSystem.IsMacOS() ? KeyModifiers.Alt : KeyModifiers.Control;
    private bool dragging;

    /// <summary>Undo the last shared transaction and reveal its endpoint.</summary>
    public void Undo() { session?.Undo(); Reveal(); }
    /// <summary>Replay the next shared transaction and reveal its endpoint.</summary>
    public void Redo() { session?.Redo(); Reveal(); }

    /// <summary>Select a zero-based match in the attached view. Assign current Matches first.</summary>
    public void SelectMatch(int index)
    {
        if (Matches is null) throw new InvalidOperationException("No search results for this view.");
        var (start, end) = Matches[index];
        Select(start, end);
    }

    /// <inheritdoc/>
    protected override void OnGotFocus(FocusChangedEventArgs e)
    {
        base.OnGotFocus(e);
        InvalidateVisual();
    }

    /// <inheritdoc/>
    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        ClosePopup();
        occurrenceRequest?.Cancel();
        input.Clear();
        base.OnLostFocus(e);
        InvalidateVisual();
    }

    /// <inheritdoc/>
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, this) || session is null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        Focus();
        var point = e.GetPosition(this);
        if (e.KeyModifiers == KeyModifiers.None && DiagnosticHit(point) is { } issue)
        {
            e.Handled = GoToDiagnostic(issue);
            return;
        }
        var hit = PointAt(point);
        if (ShowLineNumbers && point.X >= Gutter - 18 && point.X < Gutter && ToggleFold(hit.Line))
        {
            e.Handled = true;
            return;
        }
        BeginSelection(e, point, hit, ShowLineNumbers && point.X < Gutter);
        Reveal(dragging && visual.IndexOf(hit) != RowAt(point.Y));
        e.Handled = true;
    }

    /// <inheritdoc/>
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (!dragging) QueueHover(e.GetPosition(this));
        if (!dragging || !ReferenceEquals(e.Pointer.Captured, this)) return;
        var point = e.GetPosition(this);
        var hit = PointAt(point);
        DragSelection(point, hit);
        Reveal(visual.IndexOf(hit) != RowAt(point.Y));
        e.Handled = true;
    }

    /// <inheritdoc/>
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (!dragging && !ReferenceEquals(e.Pointer.Captured, this)) return;
        EndSelection();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    /// <inheritdoc/>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        EndSelection();
        base.OnPointerCaptureLost(e);
    }

    /// <inheritdoc/>
    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Delta.X == 0)
            horizontal.Value -= e.Delta.Y * RowHeight * 3;
        else
        {
            vertical.Value -= e.Delta.Y * RowHeight * 3;
            horizontal.Value -= e.Delta.X * RowHeight * 3;
        }
        e.Handled = true;
    }

    /// <inheritdoc/>
    protected override void OnTextInput(TextInputEventArgs e)
    {
        if (session is null || IsReadOnly || string.IsNullOrEmpty(e.Text)) return;
        bool inCall = IsSignatureHelpOpen || signatureWorker.IsBusy;
        input.Clear();
        session.Insert(e.Text);
        Reveal();
        e.Handled = true;
        if (Selections.Length == 1 && e.Text.Length == 1 && Language?.Completion is { } provider)
        {
            bool trigger;
            try { trigger = provider.IsTrigger(e.Text[0]); }
            catch (Exception error)
            {
                LanguageFailed?.Invoke(error);
                return;
            }
            if (trigger)
            {
                ShowCompletions();
                return;
            }
        }
        if (Language?.Signatures is not null && (e.Text is "(" or "," || inCall && e.Text is not (")" or ";")))
            ShowSignatureHelp();
    }

    /// <inheritdoc/>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (session is null || visual.Count == 0 || input.Preedit.Length > 0) return;
        if (LanguageKey(e) || ServiceKey(e) || SelectionKey(e))
        {
            e.Handled = true;
            return;
        }
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        var modifiers = e.KeyModifiers & ~KeyModifiers.Shift;
        bool command = modifiers == Shortcut;
        if (modifiers == WordModifier && e.Key is Key.Left or Key.Right or Key.Back or Key.Delete)
        {
            bool deleting = e.Key is Key.Back or Key.Delete;
            if (deleting && IsReadOnly) return;
            if (deleting) session.Delete(e.Key == Key.Back, byWord: true);
            else session.MoveWord(e.Key == Key.Right, extend: shift);
            Reveal();
            e.Handled = true;
            return;
        }
        if (!command && modifiers != KeyModifiers.None) return;
        var document = session.Document;
        var pages = Math.Max(1, (int)(viewportHeight / RowHeight) - 1);
        switch (e.Key)
        {
            case Key.A when command: session.Select(default, document.End); break;
            case Key.D when command && !shift: session.Duplicate(); break;
            case Key.Z when command && shift: session.Redo(); break;
            case Key.Z when command: session.Undo(); break;
            case Key.Y when command: session.Redo(); break;
            case Key.C or Key.X or Key.V when command: _ = ClipboardAsync(e.Key); break;
            case Key.Home when command:
            case Key.Up when command: session.MoveTo(default, shift); break;
            case Key.End when command:
            case Key.Down when command: session.MoveTo(document.End, shift); break;
            case Key.Home:
            case Key.Left when command:
            case Key.End:
            case Key.Right when command:
                MoveToRowEdge(e.Key is Key.End or Key.Right, shift);
                e.Handled = true;
                return;
            case Key.Left or Key.Right: session.MoveHorizontal(e.Key == Key.Right, shift); break;
            case Key.Up or Key.Down or Key.PageUp or Key.PageDown:
                int delta = e.Key switch { Key.Up => -1, Key.Down => 1, Key.PageUp => -pages, _ => pages };
                if (!WrapLines && !visual.HasCollapsed)
                {
                    session.MoveVertical(delta, shift);
                    break;
                }
                MoveOnVisualRows(delta, shift);
                e.Handled = true;
                return;
            case Key.Enter when !command: session.InsertNewLine(); break;
            case Key.Tab when !command && !document.IsReadOnly:
                session.Indent(outdent: shift, tabSize: TabSize);
                break;
            case Key.Back or Key.Delete when !command: session.Delete(e.Key == Key.Back); break;
            case Key.Escape when session.HasSelection: session.MoveTo(Caret); break;
            default: return;
        }
        Reveal();
        e.Handled = true;
    }

    private async Task ClipboardAsync(Key command)
    {
        if (session is not { } view || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        if (command != Key.C && view.Document.IsReadOnly) return;
        var basis = view.Document.Snapshot;
        var ranges = view.Selections;
        string? text = "";
        try
        {
            if (command == Key.V)
            {
                text = await clipboard.TryGetTextAsync();
                if (string.IsNullOrEmpty(text)) return;
            }
            else
            {
                var copy = view.CopyText();
                if (copy.Length == 0) return;
                await clipboard.SetTextAsync(copy);
                if (command == Key.C) return;
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return;
        }

        if (session != view || !IsFocused || view.Document.Snapshot != basis ||
            view.Selections != ranges) return;
        if (command == Key.X) view.Insert("");
        else if (!view.TryPaste(text)) return;
        Reveal();
    }

    private sealed class InputClient(CodeEditor owner) : TextInputMethodClient
    {
        public string Preedit { get; private set; } = "";
        public double CursorOffset { get; private set; }
        public override Visual TextViewVisual => owner;
        public override bool SupportsPreedit => true;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => "";
        public override TextSelection Selection { get; set; }
        public override Rect CursorRectangle => owner.CaretRect.Translate(new Vector(CursorOffset, 0));
        public override void SetPreeditText(string? text) => SetPreeditText(text, null);
        public override void SetPreeditText(string? text, int? cursorPos)
        {
            Preedit = text ?? "";
            if (Preedit.Length > 0) owner.ClosePopup();
            CursorOffset = 0;
            if (Preedit.Length > 0 && owner.layouts.CellWidth > 0)
            {
                using var preview = owner.layouts.Text(Preedit, owner.Colors.Ink);
                int offset = Math.Clamp(cursorPos ?? Preedit.Length, 0, Preedit.Length);
                CursorOffset = preview.TextLines[0].GetDistanceFromCharacterHit(new global::Avalonia.Media.CharacterHit(offset));
            }
            owner.InvalidateVisual();
            Moved();
        }
        public void Clear() => SetPreeditText(null);
        public void Moved() => RaiseCursorRectangleChanged();
    }

    /// <inheritdoc/>
    protected override AutomationPeer OnCreateAutomationPeer() => new EditorPeer(this);

    private sealed class EditorPeer(CodeEditor editor) : ControlAutomationPeer(editor), IValueProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;
        protected override string GetClassNameCore() => nameof(CodeEditor);
        public bool IsReadOnly => editor.session?.Document.IsReadOnly != false;
        public string Value => editor.Document?.GetText() ?? "";
        public void SetValue(string? value)
        {
            if (IsReadOnly || editor.session is not { } view) return;
            view.Select(default, view.Document.End);
            view.Insert(value ?? "");
            editor.Reveal();
        }
    }
}
