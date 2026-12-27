using System.Globalization;
using EditorKit.Core;

namespace EditorKit.Tests;

public class SnapshotTests
{
    [Fact]
    public void Pinned_view_shares_a_snapshot_but_cannot_mutate_it_or_the_live_document()
    {
        var live = new EditorDocument("line");
        var pinned = EditorDocument.ReadOnly(live.Snapshot);
        Assert.Same(live.Snapshot, pinned.Snapshot);
        using var view = new EditorSession(pinned);
        view.Select(default, pinned.End);
        live.Replace(default, default, "new\n");
        view.Insert("changed");
        view.Delete(backward: true);
        view.Indent();
        view.Undo();
        view.Redo();
        Assert.Equal("line", view.SelectedText);
        Assert.Equal("new\nline", live.GetText());
        Assert.False(pinned.CanUndo);
        Assert.Throws<InvalidOperationException>(() => pinned.Replace(default, pinned.End, ""));
        Assert.Throws<InvalidOperationException>(() => pinned.MarkSaved(live.Snapshot));
    }

    [Fact]
    public void Indent_uses_one_undo_keeps_reversed_selection_and_excludes_terminal_line()
    {
        var live = new EditorDocument("a\r\nb\r\nc");
        using var first = new EditorSession(live);
        using var second = new EditorSession(live);
        second.MoveTo(new(1, 1));
        first.Select(new(2, 0), default);
        first.Indent();
        Assert.Equal("    a\r\n    b\r\nc", live.GetText());
        Assert.Equal(new TextPoint(2, 0), first.Anchor);
        Assert.Equal(default, first.Caret);
        Assert.Equal(new TextPoint(1, 5), second.Caret);
        Assert.Equal(1, live.Version);
        second.Undo();
        Assert.Equal("a\r\nb\r\nc", live.GetText());
        Assert.False(live.IsModified);
    }

    [Fact]
    public void Outdent_handles_tabs_spaces_and_untouched_lines()
    {
        var live = new EditorDocument("  one\nnoseparator\n\tthree\n     four");
        using var view = new EditorSession(live);
        view.Select(default, live.End);
        view.Indent(outdent: true);
        Assert.Equal("one\nnoseparator\nthree\n four", live.GetText());
        Assert.Equal(live.End, view.Caret);
        view.Undo();
        Assert.False(live.IsModified);
    }

    [Fact]
    public async Task A_worker_can_read_an_old_snapshot_past_the_undo_limit()
    {
        var text = new string('x', 4096) + "\r\nalpha\n";
        var doc = new EditorDocument(text);
        var snapshot = doc.Snapshot;
        var reader = Task.Run(() =>
        {
            for (int i = 0; i < 100; i++)
            {
                Assert.Equal(text, snapshot.GetText());
                Assert.Equal("alpha", snapshot.GetLine(1));
            }
        }, TestContext.Current.CancellationToken);
        for (int i = 0; i < 600; i++) doc.Replace(default, new(0, 1), (i % 10).ToString());
        await reader;
        var writer = new StringWriter();
        snapshot.WriteTo(writer);
        Assert.Equal(text, writer.ToString());
        Assert.Equal(0, snapshot.Version);
        Assert.Equal(600, doc.Version);
        Assert.NotSame(snapshot, doc.Snapshot);
    }

    [Fact]
    public void A_late_save_marks_only_the_written_state()
    {
        var doc = new EditorDocument("a");
        Assert.False(doc.IsModified);
        doc.Replace(doc.End, doc.End, "b");
        var written = doc.Snapshot;
        doc.Replace(doc.End, doc.End, "c");
        Assert.True(doc.MarkSaved(written));
        Assert.True(doc.IsModified);
        doc.Undo();
        Assert.False(doc.IsModified);
        Assert.NotSame(written, doc.Snapshot);
        doc.Redo();
        Assert.True(doc.IsModified);
        Assert.True(doc.MarkSaved(doc.Snapshot));
        Assert.False(doc.MarkSaved(written));
        Assert.False(doc.IsModified);
        Assert.Throws<ArgumentException>(() => doc.MarkSaved(new EditorDocument().Snapshot));
    }

    [Fact]
    public void Batch_uses_one_basis_one_notification_and_one_undo()
    {
        var doc = new EditorDocument("hello\nworld\n!");
        var before = doc.Snapshot;
        var events = new List<TextChange>();
        doc.Changed += events.Add;
        var change = doc.ApplyEdits(before,
            new TextEdit(new(2, 0), new(2, 1), "end"),
            new TextEdit(new(1, 0), new(1, 5), "world"),
            new TextEdit(new(0, 0), new(0, 5), "one\ntwo"));
        Assert.NotNull(change);
        Assert.Same(change, Assert.Single(events));
        Assert.Same(before, change.Before);
        Assert.Same(doc.Snapshot, change.After);
        Assert.Equal("one\ntwo\nworld\nend", doc.GetText());
        Assert.Equal(1, doc.Version);
        Assert.Equal(2, change.Deltas.Length);
        Assert.Equal(new TextDelta(12, 1, 14, 3), change.Deltas[1]);
        Assert.Equal(new TextPoint(2, 3), change.Translate(new(1, 3)));
        Assert.Equal(new TextPoint(3, 3), change.NewEnd);

        doc.Undo();
        Assert.Equal(before.GetText(), doc.GetText());
        Assert.False(doc.CanUndo);
        Assert.False(doc.IsModified);
        Assert.Equal(new TextPoint(1, 3), events[^1].Translate(new(2, 3)));
        doc.Redo();
        Assert.Equal(change.After.GetText(), doc.GetText());
        Assert.Equal(3, doc.Version);
        Assert.Equal(3, events.Count);
    }

    [Fact]
    public void Ambiguous_invalid_foreign_and_stale_edits_preserve_text_and_redo()
    {
        var doc = new EditorDocument("abc");
        var initial = doc.Snapshot;
        doc.Replace(doc.End, doc.End, "x");
        doc.Undo();
        var basis = doc.Snapshot;
        var first = new TextEdit(default, new(0, 2), "def");
        var count = 0;
        doc.Changed += _ => count++;
        Assert.Throws<InvalidOperationException>(() => doc.ApplyEdits(initial, first));
        Assert.Throws<InvalidOperationException>(() => doc.ApplyEdits(new EditorDocument("abc").Snapshot, first));
        Assert.Throws<ArgumentException>(() => doc.ApplyEdits(basis, first, new TextEdit(default, default, "y")));
        Assert.Throws<ArgumentException>(() => doc.ApplyEdits(basis, first, new TextEdit(new(0, 1), doc.End, "q")));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            doc.ApplyEdits(basis, first, new TextEdit(new(2, 0), new(2, 1), "q")));
        Assert.Null(doc.ApplyEdits(basis, new TextEdit(default, doc.End, "abc")));
        Assert.Same(basis, doc.Snapshot);
        Assert.Equal(0, count);
        Assert.True(doc.CanRedo);
        doc.Redo();
        Assert.Equal("abcx", doc.GetText());
    }

    [Fact]
    public void Affinity_controls_which_side_of_a_boundary_an_anchor_tracks()
    {
        var doc = new EditorDocument("abcd");
        var at = new TextPoint(0, 1);
        var change = doc.ApplyEdits(doc.Snapshot,
            new TextEdit(at, at, "x\n"),
            new TextEdit(new(0, 2), doc.End, "xyz"))!;
        Assert.Equal(at, change.Translate(at));
        Assert.Equal(new TextPoint(1, 0), change.Translate(at, AnchorAffinity.After));
        Assert.Equal(new TextPoint(1, 1), change.Translate(new(0, 3)));
        Assert.Equal(new TextPoint(1, 4), change.Translate(new(0, 3), AnchorAffinity.After));
        Assert.Equal(new TextPoint(1, 4), change.Translate(new(0, 4)));
    }

    [Fact]
    public void Joining_an_existing_CR_and_LF_is_one_break_and_undo_restores_both()
    {
        var doc = new EditorDocument(new string('a', 511) + "\rx\n" + new string('b', 511));
        var original = doc.Snapshot;
        doc.Replace(new(1, 0), new(1, 1), "");
        Assert.Equal(2, doc.LineCount);
        Assert.Equal(511, doc.LongestLine);
        Assert.Equal(new TextPoint(0, 511), doc.Snapshot.GetPoint(512));
        Assert.Equal(new TextPoint(1, 0), doc.Snapshot.GetPoint(512, AnchorAffinity.After));
        Assert.Equal(513, doc.Snapshot.GetOffset(new(1, 0)));
        doc.Undo();
        Assert.Equal(3, doc.LineCount);
        Assert.Equal(original.GetText(), doc.GetText());
        Assert.Equal("x", doc.GetLine(1));
    }

    [Fact]
    public void Reentrant_edits_cannot_invalidate_view_positions_during_notification()
    {
        var doc = new EditorDocument("abc");
        doc.Changed += _ => Assert.Throws<InvalidOperationException>(() => doc.Undo());
        using var view = new EditorSession(doc);
        view.MoveTo(doc.End);
        doc.Replace(default, default, "xyz\n");
        Assert.Equal(doc.End, view.Caret);
        Assert.True(doc.CanUndo);
    }

    [Fact]
    public void Grapheme_snapping_matches_the_full_string_across_window_and_leaf_boundaries()
    {
        var text = new string('x', 510) + "\U0001F469\u200D\U0001F4BB" +
            string.Concat(Enumerable.Repeat("e\u0301", 80)) +
            new string('\u0301', 200) + "\u0600ae\u0301" +
            string.Concat(Enumerable.Repeat("\U0001F1E8\U0001F1E6", 50)) + "abc";
        var doc = new EditorDocument(text);
        int[] boundaries = [.. StringInfo.ParseCombiningCharacters(text), text.Length];
        for (int i = 0; i <= text.Length; i++)
        {
            var point = new TextPoint(0, i);
            var index = Array.BinarySearch(boundaries, i);
            Assert.Equal(boundaries[index >= 0 ? index : ~index - 1], doc.Clamp(point).Column);
            Assert.Equal(boundaries[index >= 0 ? index : ~index], doc.Clamp(point, forward: true).Column);
        }
    }
}
