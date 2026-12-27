using EditorKit.Core;

namespace EditorKit.Tests;

public class SearchTests
{
    private static SearchResults Find(TextSnapshot snapshot, string query, bool matchCase = false, bool wholeWord = false) =>
        SearchResults.Find(snapshot, query, matchCase, wholeWord, TestContext.Current.CancellationToken);

    [Fact]
    public void Literal_search_spans_rope_leaves_windows_and_logical_lines()
    {
        var text = new string('x', 16_383) + "ab\r\ncd" + new string(' ', 16_375) + "AB\r\nCD";
        var basis = new EditorDocument(text).Snapshot;
        var results = Find(basis, "ab\r\ncd");
        Assert.Equal(2, results.Count);
        Assert.Equal(16_383, results.OffsetAt(0));
        Assert.Equal(text.Length - 6, results.OffsetAt(1));
        Assert.Equal(new TextPoint(1, 2), results[0].End);
        Assert.Equal(1, results.FirstAtOrAfter(16_384));
        Assert.Equal(1, Find(basis, "ab\r\ncd", matchCase: true).Count);
        Assert.Equal(0, Find(basis, "\n").Count);
        Assert.Equal(0, Find(basis, "").Count);
    }

    [Fact]
    public void Whole_words_do_not_match_inside_identifiers_or_partial_characters()
    {
        var basis = new EditorDocument("id _id id_ id2 (ID) id\u0301 éid \U00010400id").Snapshot;
        Assert.Equal(2, Find(basis, "id", wholeWord: true).Count);
        Assert.Equal(1, Find(basis, "id", matchCase: true, wholeWord: true).Count);
        Assert.Equal(0, Find(basis, "\u0301").Count);
        Assert.Equal(0, Find(basis, "\uD801").Count);
        Assert.Equal(1, Find(basis, "d\u0301").Count);
    }

    [Fact]
    public void A_match_ending_in_the_next_window_is_not_counted_twice()
    {
        var basis = new EditorDocument(new string('a', 33_000)).Snapshot;
        var results = Find(basis, "aaa");
        Assert.Equal(11_000, results.Count);
        Assert.Equal(32_997, results.OffsetAt(results.Count - 1));
        Assert.Equal(1, Find(basis, new string('a', 20_000)).Count);
    }

    [Fact]
    public void Replace_all_uses_one_undo_and_rejects_read_only_or_superseded_results()
    {
        var doc = new EditorDocument("aAaa\r\nAAA");
        var hits = Find(doc.Snapshot, "aa");
        Assert.Equal(3, hits.Count);
        var pinned = EditorDocument.ReadOnly(doc.Snapshot);
        Assert.Throws<InvalidOperationException>(() => hits.ReplaceAll(pinned, "x"));
        hits.ReplaceAll(doc, "more");
        Assert.Equal("moremore\r\nmoreA", doc.GetText());
        Assert.Throws<InvalidOperationException>(() => hits.Replace(doc, 0, "x"));
        doc.Undo();
        Assert.Equal("aAaa\r\nAAA", doc.GetText());
        Assert.False(doc.CanUndo);
        Assert.Throws<InvalidOperationException>(() => hits.ReplaceAll(doc, "again"));
    }

    [Fact]
    public void Cancellation_and_oversize_replacement_leave_history_alone()
    {
        var doc = new EditorDocument("a b a");
        Assert.Throws<OperationCanceledException>(() =>
            SearchResults.Find(doc.Snapshot, "a", cancellationToken: new CancellationToken(true)));
        var hits = Find(doc.Snapshot, "a");
        var tooLarge = new string('a', 1 << 20);
        Assert.False(hits.FitsHistory(tooLarge, all: true));
        Assert.Throws<InvalidOperationException>(() => hits.ReplaceAll(doc, tooLarge));
        Assert.False(doc.CanUndo);
        hits.Replace(doc, 1, "x");
        Assert.Equal("a b x", doc.GetText());
    }

    [Fact]
    public void Duplicate_newline_and_word_navigation_obey_the_same_selection_contract()
    {
        var doc = new EditorDocument("    first_id = 42;\r\nnext");
        using var view = new EditorSession(doc);
        view.MoveWord(true);
        Assert.Equal(12, view.Caret.Column);
        view.MoveWord(false, extend: true);
        Assert.Equal("first_id", view.SelectedText);
        view.Duplicate();
        Assert.Equal("    first_idfirst_id = 42;", doc.GetLine(0));
        view.Undo();
        view.InsertNewLine();
        Assert.Equal("    first_id\r\n     = 42;\r\nnext", doc.GetText());
        view.Undo();
        view.Duplicate();
        Assert.Equal(doc.GetLine(0), doc.GetLine(1));
        Assert.Equal(1, view.Caret.Line);
    }
}
