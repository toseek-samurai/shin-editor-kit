using System.Windows.Automation;
using System.Windows.Automation.Provider;
using System.Windows.Automation.Text;
using EditorKit.Core;
using Endpoint = System.Windows.Automation.Text.TextPatternRangeEndpoint;

namespace EditorKit.Wpf;

public sealed partial class CodeEditor
{
    private sealed class EditorRange(EditorPeer peer, TextPoint first, TextPoint last) : ITextRangeProvider
    {
        private TextPoint start = first;
        private TextPoint end = last;
        private EditorPeer Owner => peer;
        private TextSnapshot Snapshot => peer.Check(this);

        internal void Translate(EditorKit.Core.TextChange change)
        {
            bool caret = start == end;
            end = change.After.Clamp(change.Translate(end, AnchorAffinity.After), forward: true);
            start = caret ? end : change.After.Clamp(change.Translate(start, AnchorAffinity.Before));
        }

        private EditorRange Other(ITextRangeProvider target)
        {
            if (target is not EditorRange other || other.Owner != peer)
                throw new ArgumentException("Ranges belong to different views.", nameof(target));
            _ = Snapshot;
            _ = other.Snapshot;
            return other;
        }

        private TextPoint Point(Endpoint endpoint) => endpoint switch
        {
            Endpoint.Start => start,
            Endpoint.End => end,
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint))
        };

        private void Set(Endpoint endpoint, TextPoint point)
        {
            if (endpoint == Endpoint.Start) start = point;
            else if (endpoint == Endpoint.End) end = point;
            else throw new ArgumentOutOfRangeException(nameof(endpoint));
            if (start.CompareTo(end) > 0) start = end = point;
        }

        public ITextRangeProvider Clone()
        {
            _ = Snapshot;
            return peer.Range(start, end);
        }

        public bool Compare(ITextRangeProvider range)
        {
            var other = Other(range);
            return start == other.start && end == other.end;
        }

        public int CompareEndpoints(Endpoint endpoint, ITextRangeProvider targetRange, Endpoint targetEndpoint) =>
            Point(endpoint).CompareTo(Other(targetRange).Point(targetEndpoint));

        public void MoveEndpointByRange(Endpoint endpoint, ITextRangeProvider targetRange, Endpoint targetEndpoint) =>
            Set(endpoint, Other(targetRange).Point(targetEndpoint));

        public string GetText(int maxLength)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, -1);
            var snapshot = Snapshot;
            if (maxLength < 0) return snapshot.GetText(start, end);
            int offset = snapshot.GetOffset(start);
            var limit = maxLength >= snapshot.GetOffset(end) - offset
                ? end : snapshot.Clamp(snapshot.GetPoint(offset + maxLength));
            return snapshot.GetText(start, limit);
        }

        public ITextRangeProvider? FindText(string text, bool backward, bool ignoreCase)
        {
            ArgumentException.ThrowIfNullOrEmpty(text);
            var snapshot = Snapshot;
            int lo = snapshot.GetOffset(start), hi = snapshot.GetOffset(end) - text.Length + 1;
            var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            // A window owns the candidate starts; overlap by the query tail so
            // matches crossing a block boundary are not missed in either direction.
            int stride = Math.Max(16_384, text.Length);
            while (lo < hi)
            {
                int count = Math.Min(stride, hi - lo);
                int at = backward ? hi - count : lo;
                var left = snapshot.GetPoint(at);
                int length = count - 1 + text.Length;
                var right = snapshot.GetPoint(at + length, AnchorAffinity.After);
                var block = snapshot.GetText(left, right).AsSpan(at - snapshot.GetOffset(left), length);
                while (block.Length >= text.Length)
                {
                    int i = backward ? block.LastIndexOf(text, comparison) : block.IndexOf(text, comparison);
                    if (i < 0) break;
                    var a = snapshot.GetPoint(at + i);
                    var b = snapshot.GetPoint(at + i + text.Length);
                    if (snapshot.GetOffset(a) == at + i && snapshot.GetOffset(b) == at + i + text.Length &&
                        snapshot.Clamp(a) == a && snapshot.Clamp(b) == b) return peer.Range(a, b);
                    if (backward) block = block[..(i + text.Length - 1)];
                    else { block = block[(i + 1)..]; at += i + 1; }
                }
                if (backward) hi -= count;
                else lo += count;
            }
            return null;
        }

        public object GetAttributeValue(int attributeId)
        {
            _ = Snapshot;
            if (attributeId == TextPatternIdentifiers.IsReadOnlyAttribute.Id) return peer.IsReadOnly;
            if (attributeId == TextPatternIdentifiers.FontNameAttribute.Id) return LineLayouts.Face.FontFamily.Source;
            if (attributeId == TextPatternIdentifiers.FontSizeAttribute.Id) return peer.View.FontSize * 72 / 96;
            return AutomationElementIdentifiers.NotSupported;
        }

        public ITextRangeProvider? FindAttribute(int attributeId, object value, bool backward)
        {
            var actual = GetAttributeValue(attributeId);
            return actual != AutomationElementIdentifiers.NotSupported && Equals(actual, value) ? Clone() : null;
        }

        public double[] GetBoundingRectangles()
        {
            _ = Snapshot;
            return peer.View.ScreenBounds(start, end);
        }

        public IRawElementProviderSimple GetEnclosingElement()
        {
            _ = Snapshot;
            return peer.Provider;
        }

        public IRawElementProviderSimple[] GetChildren() => [];

        private void CheckSelection()
        {
            _ = Snapshot;
            if (!peer.View.IsEnabled) throw new ElementNotEnabledException();
        }

        public void ScrollIntoView(bool alignToTop)
        {
            _ = Snapshot;
            peer.View.RevealRange(start, end, alignToTop);
        }

        public void Select()
        {
            CheckSelection();
            peer.View.Select(start, end);
        }

        public void AddToSelection()
        {
            CheckSelection();
            if (!peer.View.AddSelection(new(start, end)))
                throw new InvalidOperationException("Selection count limit reached.");
        }

        public void RemoveFromSelection()
        {
            CheckSelection();
            var kept = new List<EditorSelection>();
            int primary = 0;
            var view = peer.View;
            for (int i = 0; i < view.Selections.Length; i++)
            {
                if (view.PrimaryIndex == i) primary = kept.Count;
                var range = view.Selections[i];
                if (start == end || range.IsEmpty)
                {
                    if (range.Start != start || range.End != end) kept.Add(range);
                    continue;
                }
                if (range.End.CompareTo(start) <= 0 || range.Start.CompareTo(end) >= 0)
                    kept.Add(range);
                else
                {
                    if (range.Start.CompareTo(start) < 0)
                        kept.Add(range.IsReversed ? new(start, range.Start) : new(range.Start, start));
                    if (range.End.CompareTo(end) > 0)
                        kept.Add(range.IsReversed ? new(range.End, end) : new(end, range.End));
                }
            }
            if (kept.Count == 0) view.Select(start, start);
            else view.SetSelections(kept.ToArray(), Math.Min(primary, kept.Count - 1));
        }

        public void ExpandToEnclosingUnit(TextUnit unit) => (start, end) = Unit(Snapshot, start, unit);

        public int MoveEndpointByUnit(Endpoint endpoint, TextUnit unit, int count)
        {
            var point = Point(endpoint);
            int moved = Advance(Snapshot, ref point, unit, count, false);
            Set(endpoint, point);
            return moved;
        }

        public int Move(TextUnit unit, int count)
        {
            var snapshot = Snapshot;
            if (count == 0) return 0;
            bool empty = start == end;
            var point = empty ? start : Unit(snapshot, start, unit).Start;
            int moved = Advance(snapshot, ref point, unit, count, !empty);
            if (empty) start = end = point;
            else (start, end) = Unit(snapshot, point, unit);
            return moved;
        }

        private int Advance(TextSnapshot snapshot, ref TextPoint point, TextUnit unit, int count, bool whole)
        {
            int moved = 0;
            while (moved != count)
            {
                if (count < 0 && point == default || count > 0 && point == snapshot.End) break;
                var next = count < 0 ? Unit(snapshot, Previous(snapshot, point), unit).Start
                    : Unit(snapshot, point, unit).End;
                if (next == point || whole && next == snapshot.End) break;
                point = next;
                moved += Math.Sign(count);
            }
            return moved;
        }

        private static TextPoint Previous(TextSnapshot snapshot, TextPoint point) => point.Column > 0
            ? snapshot.Clamp(point with { Column = point.Column - 1 })
            : point.Line > 0 ? new(point.Line - 1, snapshot.GetLineLength(point.Line - 1)) : default;

        private (TextPoint Start, TextPoint End) Unit(TextSnapshot snapshot, TextPoint point, TextUnit unit)
        {
            if (snapshot.Length == 0) return default;
            if (point == snapshot.End) point = Previous(snapshot, point);
            int length = snapshot.GetLineLength(point.Line);
            TextPoint nextLine = point.Line + 1 == snapshot.LineCount ? snapshot.End : new(point.Line + 1, 0);
            switch (unit)
            {
                case TextUnit.Character:
                    return (point, point.Column == length ? nextLine :
                        snapshot.Clamp(point with { Column = point.Column + 1 }, forward: true));
                case TextUnit.Format:
                case TextUnit.Word:
                    if (point.Column == length) return (point, nextLine);
                    var word = peer.View.session!.WordAt(point);
                    return (word.Start, word.End);
                case TextUnit.Line:
                    var rows = peer.View.visual;
                    var row = rows[rows.IndexOf(point)];
                    if (row.Line != point.Line) goto case TextUnit.Paragraph;
                    return (new(point.Line, row.Start), row.End == length ? nextLine : new(point.Line, row.End));
                case TextUnit.Paragraph:
                    return (new(point.Line, 0), nextLine);
                case TextUnit.Page:
                case TextUnit.Document:
                    return (default, snapshot.End);
                default:
                    throw new ArgumentOutOfRangeException(nameof(unit));
            }
        }
    }
}
