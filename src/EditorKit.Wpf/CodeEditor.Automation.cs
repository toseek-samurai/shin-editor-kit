using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using EditorKit.Core;

namespace EditorKit.Wpf;

public sealed partial class CodeEditor
{
    /// <inheritdoc/>
    protected override AutomationPeer OnCreateAutomationPeer() => new EditorPeer(this);

    private EditorPeer? AutomationPeerForView => UIElementAutomationPeer.FromElement(this) as EditorPeer;

    private void NotifyAutomation(bool textChanged)
    {
        bool reportText = textChanged && AutomationPeer.ListenerExists(AutomationEvents.TextPatternOnTextChanged);
        bool reportSelection = AutomationPeer.ListenerExists(AutomationEvents.TextPatternOnTextSelectionChanged);
        if (!reportText && !reportSelection) return;
        var peer = UIElementAutomationPeer.CreatePeerForElement(this);
        if (reportText) peer?.RaiseAutomationEvent(AutomationEvents.TextPatternOnTextChanged);
        if (reportSelection) peer?.RaiseAutomationEvent(AutomationEvents.TextPatternOnTextSelectionChanged);
    }

    private sealed class EditorPeer(CodeEditor editor) : FrameworkElementAutomationPeer(editor), IValueProvider, ITextProvider
    {
        // Clients own ranges. Keep only weak registrations, and never let an old
        // range follow the view into a different document, even on reattachment.
        private readonly ConditionalWeakTable<EditorRange, object> ranges = new();

        internal CodeEditor View => editor;
        internal TextSnapshot Snapshot => editor.session?.Document.Snapshot ?? throw new ElementNotAvailableException();
        internal IRawElementProviderSimple Provider => ProviderFromPeer(this);

        internal EditorRange Range(TextPoint start, TextPoint end)
        {
            var range = new EditorRange(this, start, end);
            ranges.GetOrCreateValue(range);
            return range;
        }

        internal void DetachRanges() => ranges.Clear();

        internal void Translate(EditorKit.Core.TextChange change)
        {
            foreach (var (range, _) in ranges) range.Translate(change);
        }

        internal TextSnapshot Check(EditorRange range)
        {
            if (!ranges.TryGetValue(range, out _)) throw new ElementNotAvailableException();
            return Snapshot;
        }

        protected override string GetClassNameCore() => nameof(CodeEditor);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Edit;
        public override object? GetPattern(PatternInterface patternInterface) => patternInterface switch
        {
            PatternInterface.Text or PatternInterface.Value => this,
            _ => base.GetPattern(patternInterface)
        };

        public bool IsReadOnly => editor.session?.Document.IsReadOnly != false;
        public string Value => Snapshot.GetText();

        public void SetValue(string value)
        {
            if (!editor.IsEnabled) throw new ElementNotEnabledException();
            if (editor.IsComposing || editor.session?.Document is not { IsReadOnly: false } doc)
                throw new InvalidOperationException("The document cannot be replaced right now.");
            doc.Replace(default, doc.End, value);
            editor.Select(doc.End, doc.End);
        }

        public ITextRangeProvider DocumentRange => Range(default, Snapshot.End);
        public SupportedTextSelection SupportedTextSelection => SupportedTextSelection.Multiple;

        public ITextRangeProvider[] GetSelection() =>
            [.. editor.Selections.Select(r => (ITextRangeProvider)Range(r.Start, r.End))];

        public ITextRangeProvider[] GetVisibleRanges()
        {
            if (!editor.IsVisible || editor.visual.Count == 0 || editor.width <= editor.Gutter) return [];
            var result = new List<ITextRangeProvider>();
            var snapshot = Snapshot;
            for (int i = editor.FirstRow; i < editor.visual.Count && editor.Y(i) < editor.height; i++)
            {
                var row = editor.Row(i);
                double left = editor.horizontal.Value;
                double right = left + editor.width - editor.Gutter;
                if (row.Origin + row.Layout.WidthIncludingTrailingWhitespace < left || row.Origin > right) continue;
                int start = left <= row.Origin ? row.Start : row.Column(left);
                int end = right >= row.Origin + row.Layout.WidthIncludingTrailingWhitespace ? row.End : row.Column(right);
                result.Add(Range(snapshot.Clamp(new(row.Line, Math.Min(start, end))),
                    snapshot.Clamp(new(row.Line, Math.Max(start, end)), forward: true)));
            }
            return result.ToArray();
        }

        public ITextRangeProvider RangeFromPoint(Point screenLocation)
        {
            var point = editor.PointAt(editor.PointFromScreen(screenLocation));
            return Range(point, point);
        }

        public ITextRangeProvider RangeFromChild(IRawElementProviderSimple childElement) =>
            throw new ArgumentException("The text contains no embedded controls.", nameof(childElement));
    }

    private double[] ScreenBounds(TextPoint start, TextPoint end)
    {
        if (!IsVisible || visual.Count == 0 || width <= Gutter || height <= Top) return [];
        var viewport = new Rect(Gutter, Top, width - Gutter, height - Top);
        var result = new List<double>();
        for (int i = FirstRow; i < visual.Count && Y(i) < height; i++)
        {
            var segment = visual[i];
            if (segment.Line < start.Line) continue;
            if (segment.Line > end.Line) break;
            var row = Row(i);
            if (start == end)
            {
                if (visual.IndexOf(start, start == Caret && trailing) == i)
                    Add(new Rect(Left + row.X(start.Column), Y(i), 1.5, LineHeight));
                continue;
            }
            int from = segment.Line == start.Line ? start.Column : row.Start;
            int to = segment.Line == end.Line ? end.Column : row.End;
            foreach (var part in row.Bounds(from, to))
                Add(new Rect(Left + row.Origin + part.X, Y(i), part.Width, LineHeight));
        }
        return result.ToArray();

        void Add(Rect rect)
        {
            rect.Intersect(viewport);
            if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) return;
            var bounds = new Rect(PointToScreen(rect.TopLeft), PointToScreen(rect.BottomRight));
            result.Add(bounds.X);
            result.Add(bounds.Y);
            result.Add(bounds.Width);
            result.Add(bounds.Height);
        }
    }

    private void RevealRange(TextPoint start, TextPoint end, bool alignToTop)
    {
        var point = alignToTop ? start : end;
        if (visual.Reveal(point.Line)) UpdateViewport(RenderSize);
        int index = visual.IndexOf(point, !alignToTop && end != start);
        double y = index * LineHeight;
        if (!alignToTop) y += LineHeight + 2 * Top - height;
        vertical.Value = Math.Clamp(y, 0, vertical.Maximum);
        if (WrapLines) return;
        double x = Row(index).X(point.Column);
        double visible = Math.Max(0, width - Gutter - 4);
        horizontal.Value = Math.Clamp(Math.Clamp(horizontal.Value, x - visible, x), 0, horizontal.Maximum);
    }
}
