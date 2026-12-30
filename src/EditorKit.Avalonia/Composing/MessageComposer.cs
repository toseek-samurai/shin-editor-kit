using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using EditorKit.Core;

namespace EditorKit.Avalonia;

/// <summary>
/// Native multiline rich-message input. Text and selection offsets always refer to visible characters.
/// Use LoadMessage for external drafts, MessageChanged for edits. The host owns sending and suggestions.
/// </summary>
public sealed partial class MessageComposer : TextBox
{
    private readonly record struct State(MessageText Message, int Anchor, int End);
    private readonly List<State> previous = [];
    private readonly Stack<State> following = [];
    private MessagePresenter? presenter;
    private bool restoring;
    private MessageStyle? typing;
    private int typingAt = -1;
    private int groupEnd = -1;

    /// <summary>Create a composer with native text input, clipboard and IME handling.</summary>
    public MessageComposer()
    {
        AcceptsReturn = true;
        TextWrapping = TextWrapping.Wrap;
        IsUndoEnabled = false;
        ClearSelectionOnLostFocus = false;
        Template = new FuncControlTemplate<MessageComposer>(BuildInput);
        NewLine = "\n";
        SelectionBrush = new SolidColorBrush(Color.Parse("#695B99C8")).ToImmutable();
    }

    /// <summary>Current immutable rich value.</summary>
    public MessageText Message { get; private set; } = MessageText.Empty;
    /// <summary>Invoked after an edit, undo or redo. Loading a draft is silent.</summary>
    public event EventHandler? MessageChanged;
    /// <summary>Refresh toolbar state after selection or formatting changes.</summary>
    public event EventHandler? FormatChanged;
    /// <summary>True while native input has uncommitted preedit text.</summary>
    public bool IsComposing => !string.IsNullOrEmpty(presenter?.PreeditText);
    /// <summary>Foreground for links and quotes.</summary>
    public IBrush AccentBrush { get; set; } = Brushes.DodgerBlue;
    /// <summary>Background for inline code.</summary>
    public IBrush CodeBackground { get; set; } = new SolidColorBrush(Color.Parse("#304A91BA")).ToImmutable();
    /// <summary>Font used for inline code.</summary>
    public FontFamily CodeFont { get; set; } = new("Cascadia Mono, Consolas, Menlo, DejaVu Sans Mono, monospace");
    /// <summary>Beginning of the visible selection, including reverse selections.</summary>
    public int Start => Math.Min(SelectionStart, SelectionEnd);
    /// <summary>Number of selected UTF-16 code units.</summary>
    public int Length => Math.Abs(SelectionEnd - SelectionStart);
    /// <summary>Shared selection marks or pending insert style.</summary>
    public MessageStyle CurrentStyle => Length == 0 && typingAt == Start && typing.HasValue
        ? typing.Value : Message.StyleAt(Start, Length);

    /// <summary>Reset selection and all undo state, even when switching to an equal draft.</summary>
    public void LoadMessage(MessageText message)
    {
        ArgumentNullException.ThrowIfNull(message);
        previous.Clear();
        following.Clear();
        Restore(new(message, message.Text.Length, message.Text.Length), notify: false);
    }

    /// <summary>Select a range in visible text, positioning the caret at its end.</summary>
    public void SelectRange(int start, int length)
    {
        _ = Message.StyleAt(start, length);
        CaretIndex = start + length;
        SelectionStart = start;
        SelectionEnd = start + length;
    }

    /// <summary>Toggle an inline mark or quote the selected lines. Without selection the next typed text uses the mark.</summary>
    public void Toggle(MessageMark mark)
    {
        if (IsReadOnly || IsComposing || mark == MessageMark.None) return;
        int start = Start, length = Length;
        if (mark == MessageMark.Quote)
        {
            int end = start + length;
            start = Message.Text.AsSpan(0, start).LastIndexOf('\n') + 1;
            if (length == 0 || Message.Text[end - 1] != '\n')
            {
                int next = Message.Text.IndexOf('\n', end);
                end = next < 0 ? Message.Text.Length : next;
            }
            length = end - start;
        }
        var active = length > 0 ? Message.StyleAt(start, length) : CurrentStyle;
        var remove = active.Marks.HasFlag(mark);
        MessageStyle Apply(MessageStyle style) => style with { Marks = remove ? style.Marks & ~mark : style.Marks | mark };
        if (length == 0)
        {
            typingAt = Start;
            typing = Apply(active);
            groupEnd = -1;
            FormatChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        Change(Message.Format(start, length, Apply), SelectionStart, SelectionEnd);
    }

    /// <summary>Attach a validated URL to the selection, or remove its link. A bare address inserts its own label.</summary>
    public bool SetLink(string? url)
    {
        if (IsReadOnly || IsComposing || (url != null && !MessageStyle.IsWebLink(url))) return false;
        if (Length == 0)
        {
            if (url == null) return false;
            return ReplaceSelection(new MessageText(url, CurrentStyle with { Link = url }));
        }
        if (SelectedText.Contains('\n')) return false;
        Change(Message.Format(Start, Length, s => s with { Link = url }), SelectionStart, SelectionEnd);
        return true;
    }

    /// <summary>Insert a rich fragment as one undo step. Does not interpret markup.</summary>
    public bool ReplaceSelection(MessageText fragment)
    {
        ArgumentNullException.ThrowIfNull(fragment);
        if (IsReadOnly || IsComposing || MaxLength > 0 && Message.Text.Length - Length + fragment.Text.Length > MaxLength)
            return false;
        int caret = Start + fragment.Text.Length;
        Change(Message.Replace(Start, Length, fragment), caret, caret);
        return true;
    }

    /// <summary>Undo both rich formatting and text in a single history.</summary>
    public bool UndoMessage()
    {
        if (IsReadOnly || IsComposing || previous.Count == 0) return false;
        following.Push(Capture());
        var state = previous[^1];
        previous.RemoveAt(previous.Count - 1);
        Restore(state);
        return true;
    }

    /// <summary>Redo the last undone message transaction.</summary>
    public bool RedoMessage()
    {
        if (IsReadOnly || IsComposing || !following.TryPop(out var state)) return false;
        previous.Add(Capture());
        Restore(state);
        return true;
    }

    private State Capture() => new(Message, SelectionStart, SelectionEnd);

    private void Remember()
    {
        following.Clear();
        if (previous.Count == 64) previous.RemoveAt(0);
        previous.Add(Capture());
    }

    private void Change(MessageText value, int anchor, int end)
    {
        Remember();
        Restore(new(value, anchor, end));
    }

    private void Restore(State state, bool notify = true)
    {
        restoring = true;
        groupEnd = typingAt = -1;
        typing = null;
        try
        {
            Message = state.Message;
            SetCurrentValue(TextProperty, Message.Text);
            CaretIndex = state.End;
            SelectionStart = state.Anchor;
            SelectionEnd = state.End;
            presenter?.Refresh();
        }
        finally { restoring = false; }
        if (notify) MessageChanged?.Invoke(this, EventArgs.Empty);
        FormatChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        presenter = e.NameScope.Get<MessagePresenter>("PART_TextPresenter");
    }

    /// <inheritdoc/>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        bool edit = !restoring && change.Property == TextProperty && Message != null;
        if (edit) Reconcile(Text ?? string.Empty);
        base.OnPropertyChanged(change);
        if (restoring || Message == null) return;
        if (edit)
        {
            presenter?.Refresh();
            MessageChanged?.Invoke(this, EventArgs.Empty);
        }
        if (edit || change.Property == SelectionEndProperty || change.Property == SelectionStartProperty)
        {
            if (Start + Length <= Message.Text.Length && !Split(Message.Text, Start) && !Split(Message.Text, Start + Length))
                FormatChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool Split(string s, int i) => i > 0 && i < s.Length && char.IsSurrogatePair(s, i - 1);

    private void Reconcile(string value)
    {
        var old = Message.Text;
        // Prefer the actual selection when an insertion/deletion has identical neighbours.
        int start = 0, a = old.Length, b = value.Length;
        int prefix = Math.Min(Math.Min(a, b), Start);
        if (a > b && Length == 0 && Start >= a - b &&
            value.AsSpan(Start - (a - b)).SequenceEqual(old.AsSpan(Start)))
            prefix = Start - (a - b);
        while (start < prefix && old[start] == value[start]) start++;
        while (a > start && b > start && old[a - 1] == value[b - 1]) { a--; b--; }
        while (start < a && start < b && old[start] == value[start]) start++;
        if (Split(old, start) || Split(value, start)) start--;
        if (Split(old, a) || Split(value, b)) { a++; b++; }

        var style = typingAt == start && typing.HasValue ? typing.Value : Message.StyleAt(start, a - start);
        bool typingLetter = start == a && b == start + 1 && !char.IsWhiteSpace(value[start]);
        if (!typingLetter || groupEnd != start) Remember();
        groupEnd = typingLetter ? b : -1;
        typingAt = -1;
        typing = null;
        Message = Message.Replace(start, a - start, new MessageText(value[start..b], style));
    }

    /// <inheritdoc/>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (!e.Handled && !IsComposing && !IsReadOnly &&
            e.KeyModifiers is KeyModifiers.Control or KeyModifiers.Meta or
                (KeyModifiers.Control | KeyModifiers.Shift) or (KeyModifiers.Meta | KeyModifiers.Shift))
        {
            bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            switch (e.Key)
            {
                case Key.B when !shift: Toggle(MessageMark.Bold); break;
                case Key.I when !shift: Toggle(MessageMark.Italic); break;
                case Key.Z when !shift: UndoMessage(); break;
                case Key.Z or Key.Y: RedoMessage(); break;
                default: base.OnKeyDown(e); return;
            }
            e.Handled = true;
            return;
        }
        base.OnKeyDown(e);
    }
}
