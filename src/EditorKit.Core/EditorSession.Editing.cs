using System.Runtime.InteropServices;
using System.Text;

namespace EditorKit.Core;

public sealed partial class EditorSession
{
    /// <summary>Copy nonempty ranges in document order, separated by the document's line ending.</summary>
    public string CopyText()
    {
        if (Selections.Length == 1) return SelectedText;
        var text = new StringBuilder();
        foreach (var range in Selections)
        {
            if (range.IsEmpty) continue;
            if (text.Length != 0) text.Append(Document.NewLine);
            text.Append(Document.GetText(range.Start, range.End));
        }
        return text.ToString();
    }

    /// <summary>Paste one line per caret on an exact count, otherwise repeat the entire text.
    /// Returns false for read-only documents or a multi-edit beyond the undo budget.</summary>
    public bool TryPaste(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Document.IsReadOnly) return false;
        if (Selections.Length == 1) { Insert(text); return true; }
        if (text.Length > EditorDocument.HistoryCharacters) return false;

        int lines = 0;
        foreach (var _ in text.AsSpan().EnumerateLines())
            if (++lines > Selections.Length) break;
        if (lines != Selections.Length) return Repeat(text);

        var edits = new TextEdit[lines];
        int i = 0;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            var range = Selections[i];
            edits[i++] = new(range.Start, range.End, line.ToString());
        }
        return ReplaceRanges(edits);
    }

    /// <summary>Replace each range with identical text. Multi-edits beyond the undo budget are refused.</summary>
    public void Insert(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Document.IsReadOnly) return;
        if (Selections.Length == 1)
        {
            typing = true;
            try
            {
                var end = Document.Replace(Start, End, text);
                MoveTo(Document.Clamp(end, forward: true));
            }
            finally { typing = false; }
            return;
        }
        Repeat(text);
    }

    /// <summary>Replace each range with its own literal text in document order. Reject a mismatched
    /// count, a read-only view or an over-budget multi-edit without publishing any part of it.</summary>
    public bool TryInsertEach(ReadOnlySpan<string> values)
    {
        if (Document.IsReadOnly || values.Length != Selections.Length) return false;
        var edits = new TextEdit[values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            ArgumentNullException.ThrowIfNull(values[i]);
            edits[i] = new(Selections[i].Start, Selections[i].End, values[i]);
        }
        return ReplaceRanges(edits);
    }

    private bool Repeat(string text)
    {
        if ((long)text.Length * Selections.Length > EditorDocument.HistoryCharacters) return false;
        var edits = new TextEdit[Selections.Length];
        for (int i = 0; i < edits.Length; i++)
            edits[i] = new(Selections[i].Start, Selections[i].End, text);
        return ReplaceRanges(edits);
    }

    /// <summary>Insert a line ending and the leading indentation at each range.</summary>
    public void InsertNewLine()
    {
        if (Document.IsReadOnly) return;
        var edits = new TextEdit[Selections.Length];
        int line = -1;
        string prefix = "";
        long total = 0;
        for (int i = 0; i < edits.Length; i++)
        {
            var range = Selections[i];
            if (range.Start.Line != line)
            {
                line = range.Start.Line;
                prefix = Indentation(Document.Snapshot, line);
            }
            int width = Math.Min(prefix.Length, range.Start.Column);
            total += Document.NewLine.Length + width;
            if (edits.Length > 1 && total > EditorDocument.HistoryCharacters) return;
            edits[i] = new(range.Start, range.End, string.Concat(Document.NewLine, prefix.AsSpan(0, width)));
        }
        ReplaceRanges(edits);
    }

    private static string Indentation(TextSnapshot snapshot, int line)
    {
        int offset = snapshot.GetOffset(new(line, 0)), length = snapshot.GetLineLength(line);
        Span<char> block = stackalloc char[128];
        int indent = 0;
        while (indent < length)
        {
            var part = block[..Math.Min(block.Length, length - indent)];
            snapshot.CopyTo(offset + indent, part);
            int end = part.IndexOfAnyExcept(' ', '\t');
            if (end >= 0) { indent += end; break; }
            indent += part.Length;
        }
        return snapshot.GetLineSlice(line, 0, indent);
    }

    // One result per requested range, including unchanged replacements omitted
    // from the published deltas. Adjacent replacements must end independently.
    private bool ReplaceRanges(TextEdit[] edits)
    {
        if (edits.Length == 1) { Insert(edits[0].Text); return true; }
        var basis = Document.Snapshot;
        var offsets = new int[edits.Length];
        int shift = 0;
        long weight = 0;
        for (int i = 0; i < edits.Length; i++)
        {
            var edit = edits[i];
            var (start, end) = basis.Range(edit.Start, edit.End);
            weight += end - start + (long)edit.Text.Length;
            if (weight > EditorDocument.HistoryCharacters) return false;
            shift += edit.Text.Length - (end - start);
            offsets[i] = checked(end + shift);
        }
        var change = Document.ApplyEdits(basis, edits, c => new(identity, selection, Result(c.After)));
        if (change is null)
        {
            selection = Result(basis);
            desiredColumns = null;
        }
        return true;

        SelectionSet Result(TextSnapshot after)
        {
            var carets = new EditorSelection[offsets.Length];
            for (int i = 0; i < offsets.Length; i++)
                carets[i] = new(after.Clamp(after.GetPoint(offsets[i], AnchorAffinity.After), forward: true));
            return SelectionSet.Normalize(carets, PrimaryIndex);
        }
    }

    /// <summary>Delete selected text, or a grapheme or line break at each empty caret.</summary>
    public void Delete(bool backward) => Delete(backward, byWord: false);

    /// <summary>Delete selected text, or extend each empty caret to a word boundary before deleting.</summary>
    public void Delete(bool backward, bool byWord)
    {
        if (Document.IsReadOnly) return;
        var targets = Selections.ToArray();
        for (int i = 0; i < targets.Length; i++)
        {
            if (!targets[i].IsEmpty) continue;
            var point = targets[i].Caret;
            targets[i] = new(point, byWord ? WordBoundary(point, !backward) : Adjacent(point, !backward));
        }

        var edits = new List<TextEdit>(targets.Length);
        foreach (var range in SelectionSet.Normalize(targets, PrimaryIndex).Ranges)
            if (!range.IsEmpty) edits.Add(new(range.Start, range.End, ""));
        typing = true;
        try { Apply(edits); }
        finally { typing = false; }
    }

    /// <summary>Duplicate selected ranges, or each distinct caret line if no text is selected.</summary>
    public void Duplicate()
    {
        if (Document.IsReadOnly) return;
        var original = selection;
        bool lines = !Selections.Any(static range => !range.IsEmpty);
        var edits = new List<TextEdit>(Selections.Length);
        int previous = -1;
        foreach (var range in Selections)
        {
            if (lines)
            {
                int line = range.Caret.Line;
                if (line == previous) continue;
                var at = new TextPoint(line, Document.GetLineLength(line));
                edits.Add(new(at, at, Document.NewLine + Document.GetLine(line)));
                previous = line;
            }
            else if (!range.IsEmpty)
                edits.Add(new(range.End, range.End, Document.GetText(range.Start, range.End)));
        }
        Apply(edits, Copies);

        SelectionSet Copies(TextChange change)
        {
            var ranges = new EditorSelection[original.Ranges.Length];
            for (int i = 0; i < ranges.Length; i++)
            {
                var range = original.Ranges[i];
                if (lines)
                {
                    var point = change.Translate(new(range.Caret.Line, 0));
                    ranges[i] = new(change.After.Clamp(new(point.Line + 1, range.Caret.Column)));
                    continue;
                }
                var start = change.After.Clamp(change.Translate(range.End));
                var end = change.After.Clamp(change.Translate(range.End, AnchorAffinity.After), forward: true);
                ranges[i] = range.IsReversed ? new(end, start) : new(start, end);
            }
            return SelectionSet.Normalize(ranges, original.Primary);
        }
    }

    /// <summary>Place one caret at the end of every selected line, excluding an unselected final line.</summary>
    public bool AddCaretsToLineEnds()
    {
        var carets = new List<EditorSelection>();
        int primary = 0, next = 0;
        foreach (var range in Selections)
        {
            int last = LastLine(range);
            for (next = Math.Max(next, range.Start.Line); next <= last; next++)
            {
                if (carets.Count == MaximumSelections) return false;
                carets.Add(new(new TextPoint(next, Document.GetLineLength(next))));
            }
            if (range == Primary)
                primary = carets.Count - 1 - (range.IsReversed ? last - range.Start.Line : 0);
        }
        Set(carets.ToArray(), primary);
        return true;
    }

    private static int LastLine(EditorSelection range) =>
        range.End.Line - (!range.IsEmpty && range.End.Column == 0 ? 1 : 0);

    /// <summary>Indent each touched line once, or advance empty carets to individual tab stops.</summary>
    public void Indent(bool outdent = false, int tabSize = 4)
    {
        if (Document.IsReadOnly) return;
        ArgumentOutOfRangeException.ThrowIfLessThan(tabSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tabSize, 32);
        string indent = new(' ', tabSize);
        if (!outdent && !Selections.Any(static range => !range.IsEmpty))
        {
            var tabs = new TextEdit[Selections.Length];
            for (int i = 0; i < tabs.Length; i++)
            {
                var caret = Selections[i].Caret;
                tabs[i] = new(caret, caret, indent[(caret.Column % tabSize)..]);
            }
            ReplaceRanges(tabs);
            return;
        }

        int next = 0;
        var edits = new List<TextEdit>();
        foreach (var range in Selections)
        {
            int last = LastLine(range);
            for (next = Math.Max(next, range.Start.Line); next <= last; next++)
            {
                var start = new TextPoint(next, 0);
                if (!outdent)
                {
                    edits.Add(new(start, start, indent));
                    continue;
                }
                var prefix = Document.GetLineSlice(next, 0, Math.Min(tabSize, Document.GetLineLength(next)));
                int remove = prefix.StartsWith('\t') ? 1 : prefix.Length - prefix.AsSpan().TrimStart(' ').Length;
                if (remove > 0) edits.Add(new(start, new(next, remove), ""));
            }
        }
        Apply(edits);
    }

    private void Apply(List<TextEdit> edits, Func<TextChange, SelectionSet>? result = null)
    {
        if (edits.Count == 0) return;
        var basis = Document.Snapshot;
        var batch = CollectionsMarshal.AsSpan(edits);
        if (Selections.Length == 1)
        {
            var change = Document.ApplyEdits(basis, batch);
            if (change is not null && result is not null) selection = result(change);
            return;
        }
        long weight = 0;
        foreach (var edit in batch)
        {
            var (start, end) = basis.Range(edit.Start, edit.End);
            weight += end - start + (long)edit.Text.Length;
            if (weight > EditorDocument.HistoryCharacters) return;
        }
        Document.ApplyEdits(basis, batch, c => new(identity, selection, result?.Invoke(c) ?? selection.Translate(c)));
    }
}
