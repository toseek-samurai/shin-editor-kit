using EditorKit.Core;

namespace EditorKit.Tests;

public sealed class EditingFeatureTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    [Fact]
    public void StreamingLoadHandlesShortReadsAndSplitCrLfAndDoesNotOwnTheReader()
    {
        var source = new string('a', 16_383) + "\r\n" + new string('\u6771', 32_766) + "\ud83c\udf12\nend";
        using var reader = new ShortReader(source);
        var doc = EditorDocument.ReadFrom(reader, source.Length, Stop);
        Assert.Equal(-1, reader.Peek());
        Assert.Equal(3, doc.LineCount);
        Assert.Equal(32_768, doc.GetLineLength(1));
        Assert.Equal("\r\n", doc.NewLine);
        Assert.False(doc.CanUndo);
        Assert.False(doc.IsModified);
        Assert.Equal(source, doc.GetText());
        using var view = new EditorSession(doc);
        view.MoveTo(new(1, 0));
        view.Insert("change");
        view.Undo();
        Assert.Equal(source, doc.GetText());
        Assert.False(doc.IsModified);
    }

    private sealed class ShortReader(string value) : StringReader(value)
    {
        public override int Read(Span<char> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 13)]);
    }

    [Fact]
    public void StreamingLoadEnforcesTheBudgetAndCancellationBeforePublication()
    {
        using var reader = new StringReader("abcd");
        Assert.Throws<InvalidDataException>(() => EditorDocument.ReadFrom(reader, 2, Stop));
        Assert.Equal('d', reader.Read());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => EditorDocument.ReadFrom(reader, 8, cancelled.Token));
        Assert.Equal(0, EditorDocument.ReadFrom(reader, 0, Stop).Length);
    }

    [Fact]
    public void BufferCopiesAcrossLeavesAndRejectsPartialReads()
    {
        string source = new string('a', 511) + "\r\n\u6771" + new string('z', 512);
        var text = new EditorDocument(source).Snapshot;
        Span<char> part = stackalloc char[7];
        text.CopyTo(509, part);
        Assert.Equal(source.Substring(509, 7), part.ToString());
        text.CopyTo(text.Length, []);
        Assert.Throws<ArgumentOutOfRangeException>(() => text.CopyTo(-1, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => text.CopyTo(text.Length, new char[1]));
    }

    [Fact]
    public void NewLineScansOnlyTheIndentEvenAcrossBlocks()
    {
        string indent = new string(' ', 512) + "\t ";
        var doc = new EditorDocument("first\r\n" + indent + new string('x', 1024 * 1024));
        using var view = new EditorSession(doc);
        view.MoveTo(doc.End);
        long start = GC.GetAllocatedBytesForCurrentThread();
        view.InsertNewLine();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Assert.Equal(indent, doc.GetLine(2));
        Assert.True(allocated < 1024 * 1024, $"Allocated {allocated} bytes inserting a short newline.");
        view.Undo();
        Assert.False(doc.IsModified);
    }

    [Fact]
    public void BracketsWrapOneSelectionAndIgnoreClassifiedText()
    {
        var doc = new EditorDocument("text");
        using var view = new EditorSession(doc);
        view.Select(doc.End, default);
        Assert.True(view.TryTypeBracket('('));
        Assert.Equal("(text)", doc.GetText());
        Assert.Equal("text", view.SelectedText);
        view.Undo();
        Assert.Equal("text", view.SelectedText);
        view.MoveTo(doc.End);
        Assert.True(view.TryTypeBracket('{'));
        Assert.True(view.TryDeleteBracketPair());
        Assert.Equal("text", doc.GetText());
        view.Insert("([)] )");
        Assert.Null(view.MatchingBrackets());
        var analysis = new LanguageAnalysis { Tokens = [new(new(6, 1), TokenKind.String)] };
        Assert.Equal((new TextPoint(0, 4), new TextPoint(0, 9)), view.MatchingBrackets(analysis));
        view.MoveTo(new(0, 9));
        Assert.True(view.TryTypeBracket(')'));
        Assert.Equal(doc.End, view.Caret);
    }

    [Fact]
    public void FieldsTrackTypingAndImportsWithoutCrossingRevisions()
    {
        var doc = new EditorDocument("before\nfn");
        using var view = new EditorSession(doc);
        view.MoveTo(doc.End);
        var request = new CompletionRequest(doc.Snapshot, doc.Length);
        var item = new CompletionItem("call", new(7, 2), "call(x, y)", Placeholder: new(5, 1))
        {
            AdditionalStops = [new(8, 1), new(10, 0)],
            AdditionalEdits = [new(default, default, "import lib;\n")]
        };
        Assert.True(request.TryApply(view, item));
        Assert.Equal("x", view.SelectedText);
        view.Insert("longer");
        Assert.True(view.MoveSnippet());
        Assert.Equal("y", view.SelectedText);
        Assert.True(view.MoveSnippet(true));
        Assert.Equal("longer", view.SelectedText);
        Assert.True(view.MoveSnippet());
        view.Insert("value");
        Assert.True(view.MoveSnippet());
        Assert.Equal(doc.End, view.Caret);
        Assert.Equal("import lib;\nbefore\ncall(longer, value)", doc.GetText());
        view.Undo();
        Assert.False(view.HasSnippet);
        view.Undo();
        view.Undo();
        Assert.Equal("before\nfn", doc.GetText());
        Assert.False(doc.CanUndo);
        Assert.False(request.TryApply(view, item));
    }

    [Fact]
    public void InvalidStopOrOverlappingImportDoesNotChangeAnyText()
    {
        var doc = new EditorDocument("x");
        using var view = new EditorSession(doc);
        var request = new CompletionRequest(doc.Snapshot, 0);
        var item = new CompletionItem("x", new(0, 1), "a\r\nb", Placeholder: new(0, 1))
            { AdditionalStops = [new(2, 1)] };
        Assert.False(request.TryApply(view, item));
        item = item with { AdditionalStops = [new(3, 1)] };
        Assert.False(request.TryApply(view, item with { AdditionalEdits = [new(default, default, "!")] }));
        Assert.False(doc.CanUndo);
        Assert.True(request.TryApply(view, item));
        using var peer = new EditorSession(doc);
        peer.Insert("a");
        Assert.False(view.MoveSnippet());
    }

    [Fact]
    public void PatternMatchesVaryInLengthAndReplaceAsOneLiteralTransaction()
    {
        var doc = new EditorDocument("a123 5 00000\n42");
        var hits = SearchResults.FindPattern(doc.Snapshot, @"\d+", cancellationToken: Stop);
        Assert.Equal(4, hits.Count);
        Assert.Equal(3, hits.LengthAt(0));
        Assert.Equal(0, hits.FirstIntersecting(2));
        Assert.Equal(1, hits.FirstIntersecting(4));
        Assert.Equal(3, SearchResults.FindPattern(doc.Snapshot, @"\d+", wholeWord: true, cancellationToken: Stop).Count);
        hits.ReplaceAll(doc, "$1");
        Assert.Equal("a$1 $1 $1\n$1", doc.GetText());
        doc.Undo();
        Assert.Equal("a123 5 00000\n42", doc.GetText());
        Assert.Throws<InvalidOperationException>(() => hits.ReplaceAll(doc, "x"));
    }

    [Fact]
    public void PatternsRejectBackreferencesAndSkipZeroOrPartialCharacterMatches()
    {
        var basis = new EditorDocument("e\u0301\r\n").Snapshot;
        Assert.Equal(0, SearchResults.FindPattern(basis, "e|\\r|$", cancellationToken: Stop).Count);
        Assert.Throws<NotSupportedException>(() => SearchResults.FindPattern(basis, @"(a)\1", cancellationToken: Stop));
        Assert.ThrowsAny<ArgumentException>(() => SearchResults.FindPattern(basis, "[", cancellationToken: Stop));
        Assert.Throws<OperationCanceledException>(() =>
            SearchResults.FindPattern(basis, ".", cancellationToken: new CancellationToken(true)));
    }
}
