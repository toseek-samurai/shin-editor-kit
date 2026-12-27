using EditorKit.Core;

namespace EditorKit.Tests;

public class DocumentTests
{
    [Fact]
    public void Second_view_tracks_edits_without_sharing_the_caret()
    {
        var doc = new EditorDocument("one\r\ntwo\nthree");
        using var a = new EditorSession(doc);
        using var b = new EditorSession(doc);
        b.Select(new(1, 3), new(1, 1));
        a.MoveTo(new(0, 1));
        a.Insert("A\nB");
        Assert.Equal("oA\nBne\r\ntwo\nthree", doc.GetText());
        Assert.Equal("wo", b.SelectedText);
        Assert.Equal(new TextPoint(2, 1), b.Caret);
        b.Undo();
        Assert.Equal("one\r\ntwo\nthree", doc.GetText());
        Assert.Equal(new TextPoint(0, 1), b.Caret);
        Assert.False(b.HasSelection);
        a.Redo();
        Assert.Equal(new TextPoint(1, 1), a.Caret);
        Assert.Equal(new TextPoint(0, 1), b.Caret);
        Assert.Equal(3, doc.Version);
    }

    [Fact]
    public void Replacing_a_reversed_selection_is_one_edit()
    {
        var doc = new EditorDocument("abc\r\ndef\nxyz");
        using var view = new EditorSession(doc);
        view.Select(new(2, 1), new(0, 1));
        view.Insert("!\n");
        Assert.Equal("a!\nyz", doc.GetText());
        Assert.Equal(new TextPoint(1, 0), view.Caret);
        view.Undo();
        Assert.Equal("abc\r\ndef\nxyz", doc.GetText());
        Assert.False(doc.CanUndo);
        view.Insert("q");
        Assert.False(doc.CanRedo);
    }

    [Theory]
    [InlineData("e\u0301")]
    [InlineData("\U0001F469\u200D\U0001F4BB")]
    [InlineData("\U0001F1E8\U0001F1E6")]
    [InlineData("\u041F")]
    public void Navigation_and_deletion_respect_graphemes(string cluster)
    {
        var doc = new EditorDocument("x" + cluster + "\r\n");
        using var view = new EditorSession(doc);
        view.MoveTo(doc.End);
        view.Delete(backward: true);
        Assert.Equal("x" + cluster, doc.GetText());
        view.MoveHorizontal(right: false);
        Assert.Equal(1, view.Caret.Column);
        view.Delete(backward: false);
        Assert.Equal("x", doc.GetText());
        view.Undo();
        view.Delete(backward: true);
        Assert.Equal("x", doc.GetText());
    }

    [Fact]
    public void Vertical_movement_preserves_the_column_across_short_lines()
    {
        using var view = new EditorSession(new("abcdef\nb\nabcdef"));
        view.MoveTo(new(0, 5));
        view.MoveVertical(1);
        Assert.Equal(new TextPoint(1, 1), view.Caret);
        view.MoveVertical(1, extend: true);
        Assert.Equal("\nabcde", view.SelectedText);
    }

    [Fact]
    public void Large_shapes_allow_editing_at_the_end_and_undo()
    {
        var doc = new EditorDocument(new string('\n', 99999) + new string('x', 1048576));
        using var view = new EditorSession(doc);
        view.MoveTo(doc.End);
        view.Delete(backward: true);
        Assert.Equal(1048575, doc.LongestLine);
        view.Insert("\nnext");
        Assert.Equal(100001, doc.LineCount);
        view.Undo();
        view.Undo();
        Assert.Equal(1048576, doc.LongestLine);
        Assert.Equal(doc.End, view.Caret);
        Assert.Equal(100000, doc.LineCount);
    }

    [Fact]
    public void No_op_edits_and_invalid_ranges_do_not_create_history()
    {
        var doc = new EditorDocument("abc");
        doc.Replace(default, doc.End, "abc");
        Assert.Throws<ArgumentOutOfRangeException>(() => doc.Replace(doc.End, default, ""));
        Assert.False(doc.CanUndo);
        Assert.Equal(0, doc.Version);
    }

    [Fact]
    public void Editing_one_view_translates_only_affected_positions()
    {
        var doc = new EditorDocument("a\nbcde\nfg");
        using var view = new EditorSession(doc);
        view.Select(new(1, 1), new(1, 4));
        doc.Replace(new(0, 1), new(1, 2), "1\n2\n3");
        Assert.Equal(new TextPoint(0, 1), view.Anchor);
        Assert.Equal(new TextPoint(2, 3), view.Caret);
        Assert.Equal("1\n2\n3de", view.SelectedText);
    }

    [Fact]
    public void Sessions_can_detach_without_observing_later_edits()
    {
        var doc = new EditorDocument("abc");
        var view = new EditorSession(doc);
        view.MoveTo(doc.End);
        view.Dispose();
        doc.Replace(default, default, "prefix");
        Assert.Equal(new TextPoint(0, 3), view.Caret);
    }

    [Fact]
    public void A_new_edit_discards_redo_and_history_is_bounded()
    {
        var doc = new EditorDocument();
        for (var i = 0; i < 600; i++) doc.Replace(doc.End, doc.End, "x");
        while (doc.CanUndo) doc.Undo();
        Assert.Equal(88, doc.Length);
        Assert.True(doc.CanRedo);
        doc.Replace(default, doc.End, "");
        Assert.False(doc.CanRedo);
    }

    [Fact]
    public void Editing_the_middle_of_a_long_line_invalidates_cached_text_and_cluster_boundaries()
    {
        var doc = new EditorDocument(new string('X', 8192));
        using var view = new EditorSession(doc);
        view.MoveTo(new(0, 4096));
        view.Insert("e\u0301");
        Assert.Equal("Xe\u0301X", doc.GetLineSlice(0, 4095, 4));
        Assert.Equal(8194, doc.GetText().Length);
        view.Delete(backward: true);
        Assert.Equal(new string('X', 8192), doc.GetLine(0));
        view.Undo();
        Assert.Equal(new TextPoint(0, 4098), view.Caret);
        Assert.Equal(4096, doc.Clamp(new(0, 4097)).Column);
    }

    [Fact]
    public void Random_edits_match_a_string_model_including_full_undo_redo()
    {
        var random = new Random(516);
        const string original = "start\n\nline";
        var text = original;
        var doc = new EditorDocument(text);
        string[] inserts = ["", "ok", "!", "\n", "\n\n", "abc\nxyz", "left\n", "\nright"];
        for (var i = 0; i < 500; i++)
        {
            var from = random.Next(text.Length + 1);
            var to = random.Next(from, text.Length + 1);
            var value = inserts[random.Next(inserts.Length)];
            doc.Replace(Position(from), Position(to), value);
            text = text[..from] + value + text[to..];
            Assert.Equal(text, doc.GetText());
            Assert.Equal(text.Length, doc.Length);
            Assert.Equal(text.Split('\n').Max(line => line.Length), doc.LongestLine);
        }
        while (doc.CanUndo) doc.Undo();
        Assert.Equal(original, doc.GetText());
        while (doc.CanRedo) doc.Redo();
        Assert.Equal(text, doc.GetText());

        TextPoint Position(int offset)
        {
            var prefix = text.AsSpan(0, offset);
            return new(prefix.Count('\n'), offset - prefix.LastIndexOf('\n') - 1);
        }
    }
}
