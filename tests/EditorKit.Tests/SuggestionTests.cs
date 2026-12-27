using EditorKit.Core;

namespace EditorKit.Tests;

public sealed class SuggestionTests
{
    [Fact]
    public void QuickFixIsOneRevisionAndCannotReplayEvenAfterUndo()
    {
        var doc = new EditorDocument("abc\ndef");
        var before = doc.Snapshot;
        var fix = new QuickFix("Capitalize", before,
            new TextEdit(new(1, 0), new(1, 1), "D"), new TextEdit(default, new(0, 1), "A"));
        int published = 0;
        doc.Changed += _ => published++;
        Assert.False(fix.TryApply(EditorDocument.ReadOnly(before)));
        Assert.False(fix.TryApply(new EditorDocument(doc.GetText())));
        Assert.True(fix.TryApply(doc));
        Assert.Equal(1, published);
        Assert.Equal("Abc\nDef", doc.GetText());
        Assert.False(fix.TryApply(doc));
        doc.Undo();
        Assert.Equal(before.GetText(), doc.GetText());
        Assert.False(fix.TryApply(doc));
        Assert.True(doc.CanRedo);
        Assert.Equal(2, published);
    }

    [Fact]
    public void BadSecondEditCannotCommitFirstOrEvictHistory()
    {
        var doc = new EditorDocument("ab\ne\u0301");
        doc.Replace(default, default, "x");
        var basis = doc.Snapshot;
        var first = new TextEdit(default, new(0, 2), "o");
        TextEdit[] invalid =
        [
            new(new(0, 1), new(0, 2), "overlap"),
            new(new(1, 1), new(1, 2), "grapheme"),
            new(new(3, 0), new(3, 1), "outside"),
            new(doc.End, doc.End, new string('x', 2_097_150))
        ];
        foreach (var edit in invalid)
        {
            Assert.False(new QuickFix("Reject", basis, first, edit).TryApply(doc));
            Assert.Same(basis, doc.Snapshot);
        }
        doc.Undo();
        Assert.Equal("ab\ne\u0301", doc.GetText());
    }

    [Theory]
    [InlineData("e\u0301", 1, 0)]
    [InlineData("\r\n", 0, 1)]
    [InlineData("\ud83d\ude80", 1, 1)]
    public void InvalidTemplateStopsAreNotSilentlyMoved(string insertion, int start, int length)
    {
        using var view = new EditorSession(new());
        var basis = view.Document.Snapshot;
        var request = new CompletionRequest(basis, 0);
        Assert.False(request.TryApply(view, new("Reject", default, insertion, Placeholder: new(start, length))));
        Assert.Same(basis, view.Document.Snapshot);
        Assert.False(view.Document.CanUndo);
    }

    [Fact]
    public void ValidateStopAcrossInsertionJoinBeforePublishing()
    {
        using var view = new EditorSession(new("\n"));
        var request = new CompletionRequest(view.Document.Snapshot, 0);
        Assert.False(request.TryApply(view, new("Split", default, "\r")));
        Assert.False(view.Document.CanUndo);
    }
}
