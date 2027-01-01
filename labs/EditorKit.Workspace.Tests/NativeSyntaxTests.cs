using EditorKit.Core;
using EditorKit.TreeSitter;

namespace EditorKit.Workspace.Tests;

public sealed class NativeSyntaxTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(".py", "class Box:\n    def total(self):\n        return 42\n", "Box", "total")]
    [InlineData(".cs", "class Box {\n    int Total() {\n        return 42;\n    }\n}", "Box", "Total")]
    [InlineData(".rs", "struct Box { price: u32 }\nfn total() -> u32 {\n    42\n}", "Box", "total")]
    [InlineData(".go", "package main\ntype Box struct { n int }\nfunc total() int {\n    return 42\n}\n", "Box", "total")]
    [InlineData(".java", "class Box {\n    int total() {\n        return 42;\n    }\n}", "Box", "total")]
    [InlineData(".rb", "class Box\n  def total\n    42\n  end\nend", "Box", "total")]
    public async Task Native_grammar_supplies_classifications_and_precise_declarations(
        string extension, string source, string first, string second)
    {
        var buffer = new EditorDocument(source);
        using var parser = new SyntaxDocument(buffer, extension);
        var report = await parser.AnalyzeAsync(buffer.Snapshot, Stop);
        Assert.Empty(report.Diagnostics);
        Assert.Contains(report.Tokens, t => t.Kind == TokenKind.Keyword);
        Assert.Contains(report.Tokens, t => t.Kind == TokenKind.Number);
        Assert.Contains(report.Tokens, t => t.Kind == TokenKind.Function);
        Assert.NotEmpty(report.Folds);
        Assert.Null(parser.LastEdit);
        Assert.Same(report, await parser.AnalyzeAsync(buffer.Snapshot, Stop));
        var entries = parser.GetSymbols(buffer.Snapshot);
        Assert.Equal([first, second], entries.Select(s => s.Name));
        foreach (var entry in entries)
            Assert.Equal(entry.Name, source.Substring(entry.Selection.Start, entry.Selection.Length));
        var outline = DocumentOutline.Create(buffer.Snapshot, report, extension, entries, Stop);
        if (extension is ".py" or ".cs" or ".java" or ".rb")
            Assert.Equal([first, second], outline.PathAt(source.IndexOf("42", StringComparison.Ordinal)).Select(s => s.Name));
        int number = source.IndexOf("42", StringComparison.Ordinal);
        buffer.Replace(buffer.Snapshot.GetPoint(number), buffer.Snapshot.GetPoint(number + 2), "123");
        await CompareWithFresh(buffer, extension, parser);
        Assert.Equal(new TextDelta(number, 2, number, 3), parser.LastEdit);
    }

    [Fact]
    public async Task Skipped_versions_newline_changes_and_undo_match_a_cold_tree()
    {
        var doc = new EditorDocument("# \U0001F600\r\ndef total():\r\n    return 'caf\u00e9'\r\n");
        using var syntax = new SyntaxDocument(doc, ".py");
        var original = doc.Snapshot;
        await syntax.AnalyzeAsync(original, Stop);
        doc.Replace(new(0, 2), new(0, 4), "\U0001F601");
        await CompareWithFresh(doc, ".py", syntax);
        Assert.Equal(new TextDelta(2, 2, 2, 2), syntax.LastEdit);
        doc.Replace(new(0, 4), new(1, 0), "\n");
        await CompareWithFresh(doc, ".py", syntax);
        Assert.Equal(new TextDelta(4, 2, 4, 1), syntax.LastEdit);
        doc.Replace(default, default, "# \u0394\r");
        doc.Replace(new(2, 4), new(2, 9), "price");
        doc.Replace(doc.End, doc.End, "\ndef extra():\n    pass\n");
        await CompareWithFresh(doc, ".py", syntax);
        Assert.Empty(syntax.GetSymbols(original));
        Assert.Equal(["price", "extra"], syntax.GetSymbols(doc.Snapshot).Select(s => s.Name));
        doc.ApplyEdits(doc.Snapshot, new TextEdit(new(2, 4), new(2, 9), "next_price"),
            new TextEdit(new(5, 4), new(5, 9), "more"));
        await CompareWithFresh(doc, ".py", syntax);
        doc.Undo();
        doc.Undo();
        await CompareWithFresh(doc, ".py", syntax);
        Assert.Equal("price", Assert.Single(syntax.GetSymbols(doc.Snapshot)).Name);
        doc.Redo();
        await CompareWithFresh(doc, ".py", syntax);
    }

    [Fact]
    public async Task Malformed_source_recovers_and_superseded_requests_do_not_publish()
    {
        var doc = new EditorDocument("class Box {\n  int Price() { return 42; }\n}");
        using var syntax = new SyntaxDocument(doc, ".cs");
        var original = doc.Snapshot;
        await syntax.AnalyzeAsync(original, Stop);
        doc.Replace(new(2, 0), doc.End, "");
        Assert.Empty(syntax.GetSymbols(original));
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await syntax.AnalyzeAsync(doc.Snapshot, canceled.Token));
        var bad = await syntax.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.Contains(bad.Diagnostics, d => d.Code is "syntax.missing" or "syntax.unexpected");
        doc.Undo();
        await CompareWithFresh(doc, ".cs", syntax);
        Assert.Empty((await syntax.AnalyzeAsync(original, Stop)).Tokens);
        Assert.Empty((await syntax.AnalyzeAsync(new EditorDocument("class Other {}").Snapshot, Stop)).Tokens);
        Assert.Equal(2, syntax.GetSymbols(doc.Snapshot).Length);
        syntax.Dispose();
        Assert.Empty(syntax.GetSymbols(doc.Snapshot));
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await syntax.AnalyzeAsync(doc.Snapshot, Stop));
    }

    [Fact]
    public async Task Presentation_reuse_preserves_offsets_after_shifts_renames_and_syntax_changes()
    {
        var doc = new EditorDocument(string.Concat(Enumerable.Range(0, 32)
            .Select(i => $"def part{i:D2}():\r\n    # \U0001F600\r\n    return {i}\r\n\r\n")));
        using var parser = new SyntaxDocument(doc, ".py");
        await parser.AnalyzeAsync(doc.Snapshot, Stop);
        doc.Replace(new(8, 4), new(8, 10), "longer");
        await CompareWithFresh(doc, ".py", parser);
        Assert.Equal("longer", parser.GetSymbols(doc.Snapshot)[2].Name);
        Assert.InRange(parser.ReusedBlocks, 1, 31);
        doc.Replace(default, default, "# heading\n\n");
        await CompareWithFresh(doc, ".py", parser);
        Assert.True(parser.ReusedBlocks > 0);
        doc.Replace(new(6, 0), new(10, 0), "");
        await CompareWithFresh(doc, ".py", parser);
        doc.Replace(default, default, "'''\n");
        await CompareWithFresh(doc, ".py", parser);
        doc.Replace(new(20, 0), new(20, 0), "'''\n");
        await CompareWithFresh(doc, ".py", parser);
        doc.Undo();
        doc.Undo();
        await CompareWithFresh(doc, ".py", parser);
    }

    [Fact]
    public async Task A_truncated_outline_cannot_hide_later_symbols_after_removing_the_prefix()
    {
        var doc = new EditorDocument(string.Concat(Enumerable.Range(0, 515)
            .Select(i => $"def part{i:D3}():\n    return {i}\n")));
        using var parser = new SyntaxDocument(doc, ".py");
        await parser.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.Equal(512, parser.GetSymbols(doc.Snapshot).Length);
        doc.Replace(default, new(12, 0), "");
        await CompareWithFresh(doc, ".py", parser);
        Assert.Equal("part514", parser.GetSymbols(doc.Snapshot)[^1].Name);
    }

    [Fact]
    public async Task Punctuation_requires_a_clean_trial_and_a_current_snapshot()
    {
        var doc = new EditorDocument("def total(items)\n    return sum(items)\n");
        using var syntax = new SyntaxDocument(doc, ".py");
        var text = doc.Snapshot;
        var report = await syntax.AnalyzeAsync(text, Stop);
        var issue = Assert.Single(report.Diagnostics);
        Assert.Equal(new TextSpan(16, 0), issue.Span);
        var fix = Assert.IsType<QuickFix>(issue.Fix);
        Assert.Same(text, doc.Snapshot);
        Assert.True(fix.TryApply(doc));
        Assert.Empty((await syntax.AnalyzeAsync(doc.Snapshot, Stop)).Diagnostics);
        doc.Undo();
        Assert.False(fix.TryApply(doc));
        doc.Replace(doc.End, doc.End, "def other(\n");
        var incomplete = await syntax.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.NotEmpty(incomplete.Diagnostics);
        Assert.All(incomplete.Diagnostics, diagnostic => Assert.Null(diagnostic.Fix));
    }

    [Fact]
    public async Task Bounds_and_language_allowlist_are_enforced_before_native_parsing()
    {
        var doc = new EditorDocument(new string(' ', 262_145));
        Assert.False(SyntaxDocument.Supports("arbitrary"));
        Assert.Throws<NotSupportedException>(() => new SyntaxDocument(doc, ".unknown"));
        using var syntax = new SyntaxDocument(doc, ".py");
        var limited = await syntax.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.Equal("syntax.limit", Assert.Single(limited.Diagnostics).Code);
        Assert.False(limited.HasDiagnosticReport);
        doc.Replace(default, doc.End, "pass");
        Assert.NotEmpty((await syntax.AnalyzeAsync(doc.Snapshot, Stop)).Tokens);
        Assert.Null(syntax.LastEdit);
    }

    private static async Task CompareWithFresh(EditorDocument doc, string extension, SyntaxDocument syntax)
    {
        using var fresh = new SyntaxDocument(doc, extension);
        var actual = await syntax.AnalyzeAsync(doc.Snapshot, Stop);
        var expected = await fresh.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.Equal(expected.Tokens.ToArray(), actual.Tokens.ToArray());
        Assert.Equal(expected.Diagnostics.Select(d => (d.Code, d.Message, d.Span, d.Fix?.Title)),
            actual.Diagnostics.Select(d => (d.Code, d.Message, d.Span, d.Fix?.Title)));
        Assert.Equal(expected.Folds.ToArray(), actual.Folds.ToArray());
        Assert.Equal(fresh.GetSymbols(doc.Snapshot).ToArray(), syntax.GetSymbols(doc.Snapshot).ToArray());
        int end = 0;
        foreach (var item in actual.Tokens)
        {
            Assert.InRange(item.Span.Start, end, doc.Length - 1);
            end = item.Span.End;
            Assert.InRange(end, item.Span.Start + 1, doc.Length);
        }
    }
}
