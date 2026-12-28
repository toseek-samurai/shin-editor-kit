using EditorKit.Core;

namespace EditorKit.Tests;

public class SelectionTests
{
    private static EditorSelection At(int column, int line = 0) => new(new TextPoint(line, column));
    private static EditorSelection Span(int from, int to, int line = 0) => new(new(line, from), new(line, to));

    [Fact]
    public void Word_commands_cross_chunks_and_preserve_separator_and_line_rules()
    {
        string word = new string('a', 5000) + "_9";
        string gap = new string(' ', 513);
        string original = "first\r\n" + gap + word + "  tail";
        using var view = new EditorSession(new(original));
        int end = gap.Length + word.Length;
        Assert.Equal(Span(gap.Length, end, 1), view.WordAt(new(1, 4096)));
        Assert.Equal(Span(end, end + 1, 1), view.WordAt(new(1, end)));
        view.MoveTo(new(0, 5));
        view.MoveWord(true);
        Assert.Equal(new TextPoint(1, 0), view.Caret);
        view.MoveWord(true);
        Assert.Equal(new TextPoint(1, end), view.Caret);
        view.MoveWord(false);
        Assert.Equal(new TextPoint(1, gap.Length), view.Caret);
        view.Delete(false, byWord: true);
        Assert.Equal(gap + "  tail", view.Document.GetLine(1));
        view.Undo();
        Assert.Equal(original, view.Document.GetText());
        view.MoveTo(new(1, 0));
        view.Delete(false, byWord: true);
        Assert.Equal("  tail", view.Document.GetLine(1));
    }

    [Fact]
    public void Word_queries_on_a_megabyte_line_do_not_allocate_line_copies()
    {
        using var view = new EditorSession(new(string.Concat(Enumerable.Repeat("one two ", 131072))));
        var hit = new TextPoint(0, 65537);
        Assert.Equal(Span(65536, 65539), view.WordAt(hit));
        long before = GC.GetAllocatedBytesForCurrentThread();
        int sum = 0;
        for (int i = 0; i < 200; i++) sum += view.WordAt(hit).End.Column;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(65539 * 200, sum);
        Assert.True(allocated < 65536, $"Unexpected allocations: {allocated} bytes.");
    }

    [Fact]
    public void Word_at_a_nonword_grapheme_returns_the_whole_text_element()
    {
        using var view = new EditorSession(new("e\u0301!\r\n\U0001F680\r\n"));
        Assert.Equal(Span(0, 2), view.WordAt(new(0, 1)));
        Assert.Equal(Span(2, 3), view.WordAt(new(0, 3)));
        Assert.Equal(Span(0, 2, 1), view.WordAt(new(1, 2)));
        Assert.Equal(At(0, 2), view.WordAt(new(2, 0)));
    }

    [Fact]
    public void Individual_replacements_are_literal_ordered_and_all_or_nothing()
    {
        using var view = new EditorSession(new("abc | xyz"));
        view.SetSelections([Span(9, 6), Span(0, 3)]);
        var ranges = view.Selections;
        Assert.False(view.TryInsertEach(["missing"]));
        Assert.False(view.TryInsertEach(["large", new string('x', 2_097_152)]));
        Assert.Equal(0, view.Document.Version);
        Assert.Equal(ranges, view.Selections);
        Assert.True(view.TryInsertEach(["left\r\nline", "right"]));
        Assert.Equal("left\r\nline | right", view.Document.GetText());
        Assert.Equal([At(4, 1), At(12, 1)], view.Selections.ToArray());
        Assert.Equal(1, view.PrimaryIndex);
        view.Undo();
        Assert.Equal(ranges, view.Selections);
    }

    [Fact]
    public void Line_end_carets_ignore_a_terminal_zero_column_and_refuse_partial_results()
    {
        using var view = new EditorSession(new("one\n\nabc\nx\n" + new string('\n', 10_000)));
        view.Select(new(3, 0), default);
        Assert.True(view.AddCaretsToLineEnds());
        Assert.Equal([At(3), At(0, 1), At(3, 2)], view.Selections.ToArray());
        Assert.Equal(0, view.PrimaryIndex);
        view.Select(default, view.Document.End);
        Assert.False(view.AddCaretsToLineEnds());
        Assert.Equal(view.Document.End, Assert.Single(view.Selections).Caret);
        Assert.False(view.SelectAllMatches(SearchResults.Find(view.Document.Snapshot, "\n",
            cancellationToken: TestContext.Current.CancellationToken)));
        Assert.Equal(0, view.Document.Version);
    }

    [Fact]
    public void Compact_history_replays_random_adjacent_and_separated_ranges_across_tree_boundaries()
    {
        const string original = "AA00 0123456789\nBB01 9876543210\r\n";
        using var view = new EditorSession(new(string.Concat(Enumerable.Repeat(original, 100))));
        var doc = view.Document;
        var random = new Random(18401);
        var revisions = new List<(string Text, EditorSelection[] Ranges, int Primary)>();
        TextSnapshot? saved = null;
        for (int round = 0; round < 24; round++)
        {
            var basis = doc.Snapshot;
            var text = basis.GetText();
            var ranges = new List<EditorSelection>();
            var expected = new System.Text.StringBuilder();
            string insert = round % 3 == 0 ? "" : round % 3 == 1 ? "Q\r\n12" : "\n";
            int position = 0;
            while (position < text.Length - 60)
            {
                int start = position + random.Next(0, 36);
                int end = start + random.Next(1, 8);
                var left = basis.GetPoint(start, AnchorAffinity.After);
                var right = basis.GetPoint(end, AnchorAffinity.After);
                if (left == right) continue;
                ranges.Add(random.Next(2) == 0 ? new(left, right) : new(right, left));
                expected.Append(text, position, basis.GetOffset(left) - position).Append(insert);
                position = basis.GetOffset(right);
            }
            expected.Append(text, position, text.Length - position);
            view.SetSelections(ranges.ToArray(), ranges.Count / 2);
            revisions.Add((text, view.Selections.ToArray(), view.PrimaryIndex));
            view.Insert(insert);
            Assert.Equal(expected.ToString(), doc.GetText());
            if (round == 10)
            {
                saved = doc.Snapshot;
                Assert.True(doc.MarkSaved(saved));
            }
        }
        string final = doc.GetText();
        for (int i = revisions.Count - 1; i >= 0; i--)
        {
            view.Undo();
            Assert.Equal(revisions[i].Text, doc.GetText());
            Assert.Equal(revisions[i].Ranges, view.Selections.ToArray());
            Assert.Equal(revisions[i].Primary, view.PrimaryIndex);
            Assert.Equal(i != 11, doc.IsModified);
        }
        Assert.False(doc.CanUndo);
        for (int i = 0; i < revisions.Count; i++)
        {
            view.Redo();
            Assert.Equal(i + 1 < revisions.Count ? revisions[i + 1].Text : final, doc.GetText());
            Assert.Equal(i != 10, doc.IsModified);
        }
        Assert.Equal(revisions[11].Text, saved!.GetText());
        Assert.False(doc.CanRedo);
    }

    [Fact]
    public void Inverse_of_adjacent_deletions_obeys_both_affinities_and_repeats_without_drift()
    {
        string original = string.Concat(Enumerable.Repeat("abcd", 500));
        using var view = new EditorSession(new(original));
        view.SetSelections(Enumerable.Range(0, 500).Select(i => Span(i * 4, i * 4 + 4)).ToArray());
        view.Insert("");
        Assert.Equal(0, view.Document.Length);
        TextChange? last = null;
        view.Document.Changed += change => last = change;
        for (int i = 0; i < 3; i++)
        {
            view.Undo();
            Assert.Equal(default, last!.Translate(default));
            Assert.Equal(new TextPoint(0, original.Length), last.Translate(default, AnchorAffinity.After));
            Assert.Equal(original, view.Document.GetText());
            view.Redo();
            Assert.Equal(0, view.Document.Length);
        }
    }

    [Fact]
    public void History_keeps_neither_disposed_sessions_nor_obsolete_large_snapshots_alive()
    {
        var doc = new EditorDocument(new string('v', 2048));
        var (view, revision) = Edit(doc);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(view.IsAlive);
        Assert.False(revision.IsAlive);
        doc.Undo();
        Assert.Equal(2048, doc.Length);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static (WeakReference, WeakReference) Edit(EditorDocument doc)
        {
            using var view = new EditorSession(doc);
            var revision = doc.Snapshot;
            view.SetSelections(Enumerable.Range(0, 128).Select(i => At(16 * i)).ToArray());
            view.Insert("Q");
            return (new(view), new(revision));
        }
    }

    [Fact]
    public void A_short_history_remains_usable_after_crossing_the_cursor_budget()
    {
        using var view = new EditorSession(new(new string('x', EditorSession.MaximumSelections)));
        view.SetSelections(Enumerable.Range(0, EditorSession.MaximumSelections).Select(i => At(i)).ToArray());
        for (int i = 0; i < 16; i++) view.Insert("a");
        string final = view.Document.GetText();
        int steps = 0;
        while (view.Document.CanUndo) { view.Undo(); steps++; }
        Assert.InRange(steps, 1, 15);
        while (view.Document.CanRedo) view.Redo();
        Assert.Equal(final, view.Document.GetText());
        Assert.Equal(EditorSession.MaximumSelections, view.Selections.Length);
    }

    [Fact]
    public void Normalization_merges_overlaps_not_neighbors_and_tracks_the_primary_direction()
    {
        using var view = new EditorSession(new("abcdefghij"));
        EditorSelection[] input = [At(100), Span(5, 2), Span(1, 4), At(3), Span(5, 7), At(10)];
        view.SetSelections(input, 1);
        input[1] = default;
        Assert.Equal([Span(5, 1), Span(5, 7), At(10)], view.Selections.ToArray());
        Assert.Equal(0, view.PrimaryIndex);
        Assert.Equal("bcde", view.SelectedText);
        Assert.Equal("bcde\nfg", view.CopyText());
        var before = view.Selections;
        view.AddSelection(At(0));
        Assert.Equal(0, view.PrimaryIndex);
        Assert.Equal(3, before.Length);
        view.ClearSecondarySelections();
        Assert.Equal(At(0), Assert.Single(view.Selections));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.SetSelections([]));
        Assert.Throws<ArgumentOutOfRangeException>(() => view.SetSelections([At(0)], 1));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            view.SetSelections(new EditorSelection[EditorSession.MaximumSelections + 1]));
    }

    [Fact]
    public void One_publication_per_command_and_only_the_author_restores_its_ranges()
    {
        var doc = new EditorDocument("one two three");
        using var view = new EditorSession(doc);
        using var peer = new EditorSession(doc);
        peer.SetSelections([At(4), At(7)]);
        view.SetSelections([Span(13, 8), Span(0, 3)]);
        var before = view.Selections;
        int calls = 0;
        doc.Changed += _ => calls++;
        view.Insert("!");
        Assert.Equal("! two !", doc.GetText());
        Assert.Equal([At(1), At(7)], view.Selections.ToArray());
        Assert.Equal([At(2), At(5)], peer.Selections.ToArray());
        Assert.Equal(1, calls);
        Assert.Equal(1, view.PrimaryIndex);
        view.MoveTo(default);
        peer.Undo();
        Assert.Equal("one two three", doc.GetText());
        Assert.Equal(before, view.Selections);
        Assert.Equal([At(4), At(7)], peer.Selections.ToArray());
        Assert.False(doc.CanUndo);
        view.Redo();
        Assert.Equal([At(1), At(7)], view.Selections.ToArray());
        Assert.Equal(3, calls);
        view.Undo();
        view.Insert("new");
        Assert.False(doc.CanRedo);
    }

    [Fact]
    public void Adjacent_ranges_end_independently_even_when_some_edits_are_no_ops()
    {
        using var view = new EditorSession(new("aabbcc"));
        view.SetSelections([Span(0, 2), Span(4, 2), Span(4, 6)], 1);
        Assert.True(view.TryPaste("aa\r\nX\nY"));
        Assert.Equal("aaXY", view.Document.GetText());
        Assert.Equal([At(2), At(3), At(4)], view.Selections.ToArray());
        view.Undo();
        view.Insert("");
        Assert.Equal("", view.Document.GetText());
        Assert.Equal(At(0), Assert.Single(view.Selections));
        view.Undo();
        Assert.Equal(3, view.Selections.Length);
        var snapshot = view.Document.Snapshot;
        Assert.True(view.TryPaste("aa\nbb\ncc"));
        Assert.Same(snapshot, view.Document.Snapshot);
        Assert.Equal([At(2), At(4), At(6)], view.Selections.ToArray());
    }

    [Fact]
    public void Clipboard_distinguishes_distributed_lines_from_repeated_multiline_text()
    {
        using var view = new EditorSession(new("x\r\ny\r\nz"));
        view.SetSelections([Span(0, 1, 2), Span(0, 1), Span(1, 0, 1)]);
        Assert.Equal("x\r\ny\r\nz", view.CopyText());
        Assert.True(view.TryPaste("a\rb\nc"));
        Assert.Equal("a\r\nb\r\nc", view.Document.GetText());
        view.Undo();
        Assert.True(view.TryPaste("A\nB"));
        Assert.Equal("A\nB\r\nA\nB\r\nA\nB", view.Document.GetText());
        Assert.Equal([At(1, 1), At(1, 3), At(1, 5)], view.Selections.ToArray());
        view.Undo();
        Assert.True(view.TryPaste("one\ntwo\n"));
        Assert.Equal("one\r\ntwo\r\n", view.Document.GetText());
    }

    [Fact]
    public void Deletion_does_not_split_clusters_or_CRLF_and_normalizes_overlapping_word_deletes()
    {
        const string text = "e\u0301\r\n\U0001F469\u200D\U0001F4BB! abcdef";
        using var view = new EditorSession(new(text));
        view.SetSelections([At(1), At(1, 1)]);
        Assert.Equal([At(0), At(0, 1)], view.Selections.ToArray());
        view.Delete(false);
        Assert.Equal("\r\n! abcdef", view.Document.GetText());
        view.Undo();
        view.SetSelections([At(0, 1), At(10, 1), At(13, 1)]);
        view.Delete(true, byWord: true);
        Assert.Equal("e\u0301\U0001F469\u200D\U0001F4BB! ", view.Document.GetText());
        Assert.Equal([At(2), At(9)], view.Selections.ToArray());
        view.Undo();
        Assert.Equal(text, view.Document.GetText());
        Assert.Equal(3, view.Selections.Length);
    }

    [Fact]
    public void Desired_columns_and_direction_are_independent()
    {
        using var view = new EditorSession(new("abcdef\nx\nabcdef\nabcdef\n\nabcdef"));
        view.SetSelections([At(5), At(3, 3)], 1);
        view.MoveVertical(1);
        Assert.Equal([At(1, 1), At(0, 4)], view.Selections.ToArray());
        view.MoveVertical(1, extend: true);
        Assert.Equal(new TextPoint(2, 5), view.Selections[0].Caret);
        Assert.Equal(new TextPoint(5, 3), view.Caret);
        view.MoveHorizontal(false);
        Assert.Equal([At(1, 1), At(0, 4)], view.Selections.ToArray());
        view.MoveWord(false, extend: true);
        Assert.True(view.Selections.All(s => s.IsReversed));
    }

    [Fact]
    public void Indentation_and_duplicate_visit_a_shared_line_only_once()
    {
        using var view = new EditorSession(new("abcde\n xyz"));
        view.SetSelections([At(1), At(3), At(1, 1)]);
        view.Duplicate();
        Assert.Equal("abcde\nabcde\n xyz\n xyz", view.Document.GetText());
        Assert.Equal([At(1, 1), At(3, 1), At(1, 3)], view.Selections.ToArray());
        view.Undo();
        view.Indent();
        Assert.Equal("a   bc de\n    xyz", view.Document.GetText());
        view.Undo();
        view.SetSelections([Span(0, 1), Span(4, 3), At(1, 1)]);
        view.Indent(tabSize: 2);
        Assert.Equal("  abcde\n   xyz", view.Document.GetText());
        Assert.True(view.Selections[1].IsReversed);
        view.Indent(outdent: true, tabSize: 2);
        Assert.Equal("abcde\n xyz", view.Document.GetText());
        view.Duplicate();
        Assert.Equal("aabcdde\n xyz", view.Document.GetText());
        Assert.Equal("a\nd", view.CopyText());
    }

    [Fact]
    public void Enter_uses_original_indentation_and_handles_a_mix_of_ranges_and_carets()
    {
        using var view = new EditorSession(new("   abc\r\n\tx"));
        view.SetSelections([Span(5, 4), At(2, 1)]);
        view.InsertNewLine();
        Assert.Equal("   a\r\n   c\r\n\tx\r\n\t", view.Document.GetText());
        Assert.Equal([At(3, 1), At(1, 3)], view.Selections.ToArray());
        view.Undo();
        Assert.True(view.Selections[0].IsReversed);
        view.Delete(false);
        Assert.Equal("   ac\r\n\tx", view.Document.GetText());
    }

    [Fact]
    public void Search_can_wrap_skip_taken_ranges_and_reject_stale_results()
    {
        using var view = new EditorSession(new("Ab aB ab"));
        var matches = SearchResults.Find(view.Document.Snapshot, "ab", cancellationToken: TestContext.Current.CancellationToken);
        view.Select(new(0, 6), new(0, 8));
        Assert.True(view.AddNextMatch(matches));
        Assert.Equal("Ab", view.SelectedText);
        Assert.True(view.AddNextMatch(matches));
        Assert.False(view.AddNextMatch(matches));
        Assert.Equal(1, view.PrimaryIndex);
        view.ClearSecondarySelections();
        Assert.True(view.SelectAllMatches(matches));
        Assert.Equal(1, view.PrimaryIndex);
        view.Insert("x");
        Assert.False(view.SelectAllMatches(matches));
        Assert.False(view.AddNextMatch(matches));
        Assert.Equal("x x x", view.Document.GetText());
    }

    [Fact]
    public void Pinned_and_oversized_edits_and_single_caret_suggestions_cannot_mutate_multiple_ranges()
    {
        using var view = new EditorSession(new("a b"));
        view.SetSelections([At(0), At(2)]);
        var before = view.Document.Snapshot;
        Assert.False(view.TryPaste(new string('z', 1_048_577)));
        Assert.False(new CompletionRequest(before, 0).TryApply(view, new("x", new(0, 0), "x")));
        Assert.Same(before, view.Document.Snapshot);
        using var pinned = new EditorSession(EditorDocument.ReadOnly(before));
        pinned.SetSelections(view.Selections.AsSpan());
        Assert.False(pinned.TryPaste("1\n2"));
        pinned.InsertNewLine();
        pinned.Delete(false);
        pinned.Indent();
        pinned.Duplicate();
        Assert.Same(before, pinned.Document.Snapshot);
        Assert.Equal(2, pinned.Selections.Length);
    }

    [Fact]
    public void Thousands_of_carets_share_a_transaction_and_a_second_view_translates_all_ranges()
    {
        int count = EditorSession.MaximumSelections;
        using var view = new EditorSession(new(string.Concat(Enumerable.Repeat("ab\n", count))));
        using var other = new EditorSession(view.Document);
        var matches = SearchResults.Find(view.Document.Snapshot, "a", cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(view.SelectAllMatches(matches));
        other.SetSelections(Enumerable.Range(0, count).Select(i => At(2, i)).ToArray());
        view.Insert("XX");
        Assert.Equal(1, view.Document.Version);
        Assert.Equal(count, other.Selections.Length);
        Assert.Equal(At(3, count - 1), other.Selections[^1]);
        view.Undo();
        Assert.False(view.Document.CanUndo);
        Assert.Equal(At(2, count - 1), other.Selections[^1]);
        Assert.Equal(count, view.Selections.Length);
    }
}
