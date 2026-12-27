using System.Collections.Immutable;
using EditorKit.Core;
using EditorKit.Json;
using EditorKit.Markdown;

namespace EditorKit.Tests;

public sealed class ProjectionTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;
    private const string Schema = """
        {"type":"object","properties":{
          "mode":{"type":"string","enum":["dark","light"],"description":"Theme"},
          "count":{"type":"integer"}
        }}
        """;

    private static EditorLanguage Markdown() => MarkdownLanguage.Create(("JSON", JsonLanguage.Create(Schema)));

    [Fact]
    public void ProjectionRoundTripsOnlyUnambiguousPositions()
    {
        const string text = "xxab\\nC${id}zz!";
        var source = new EditorDocument(text).Snapshot;
        var map = new TextProjection(source, new(2, text.Length - 3),
            new ProjectionChange(new(4, 2), "\n"), new ProjectionChange(new(7, 5), "?", true));
        Assert.Equal("ab\nC?zz", map.Content.GetText());
        for (int i = 0; i <= source.Length; i++)
        {
            bool valid = map.TryToContent(i, out int child);
            Assert.Equal(i is 2 or 3 or 4 or 6 or 7 or 12 or 13 or 14, valid);
            if (!valid) continue;
            Assert.True(map.TryToHost(new(child, 0), out var point));
            Assert.Equal(i, point.Start);
        }
        Assert.True(map.TryToHost(new(1, 3), out var literal));
        Assert.Equal(new TextSpan(3, 4), literal);
        Assert.False(map.TryToHost(new(4, 1), out _));
        Assert.False(map.TryToHost(new(0, 7), out _));
        Assert.False(map.TryToHost(new(3, int.MaxValue), out _));
        Assert.False(map.TryToHost(new(-1, 1), out _));
    }

    [Fact]
    public void ContinuationsAndPartialEscapesAreNotEditable()
    {
        var host = new EditorDocument("xx\\\n\\u{1f600}y").Snapshot;
        var map = new TextProjection(host, new(0, host.Length),
            new ProjectionChange(new(2, 2), ""), new ProjectionChange(new(4, 9), "\ud83d\ude00"));
        Assert.Equal("xx\ud83d\ude00y", map.Content.GetText());
        Assert.False(map.TryToHost(new(2, 0), out _));
        Assert.False(map.TryToHost(new(3, 0), out _));
        Assert.False(map.TryToContent(4, out _));
        Assert.False(map.TryToHost(new(1, 3), out _));
        Assert.Throws<ArgumentException>(() => new TextProjection(host, new(0, host.Length),
            new ProjectionChange(new(0, 2), "a"), new ProjectionChange(new(1, 1), "b")));
    }

    [Theory]
    [InlineData("~~~JSON info", "~~~~")]
    [InlineData("~~~json", "~~~    ")]
    [InlineData("````json", "````")]
    [InlineData("  ```Json abc", "  ```")]
    public async Task MappedFixTokensHoverFoldsAndUndo(string open, string close)
    {
        var original = "# \ud83c\udf19 \u041d\u043e\u0447\u044c\r\n\r\n" + open +
            "\r\n  {\r\n    \"mode\": \"Dark\"\r\n  }\r\n" + close + "\r\nAfter";
        var doc = new EditorDocument(original);
        var before = doc.Snapshot;
        var analysis = await Markdown().Analyzer!.AnalyzeAsync(before, Stop);
        int key = original.IndexOf("\"mode\"", StringComparison.Ordinal);
        Assert.Contains("Theme", analysis.HoverAt(key));
        Assert.Equal("JSON", analysis.LanguageAt(key));
        Assert.Null(analysis.LanguageAt(original.IndexOf(close, original.IndexOf("Dark", StringComparison.Ordinal), StringComparison.Ordinal)));
        Assert.Contains(analysis.Tokens, t => t.Span == new TextSpan(key, 6) && t.Kind == TokenKind.Property);
        Assert.Contains(new FoldRange(2, 6), analysis.Folds);
        Assert.Contains(new FoldRange(3, 5), analysis.Folds);
        var error = Assert.Single(analysis.Diagnostics);
        Assert.Equal("\"Dark\"", original[error.Span.Start..error.Span.End]);
        Assert.NotNull(error.Fix);
        Assert.Same(before, error.Fix.Snapshot);
        Assert.True(error.Fix.TryApply(doc));
        Assert.Equal(original.Replace("Dark", "dark"), doc.GetText());
        doc.Undo();
        Assert.Equal(original, doc.GetText());
        Assert.False(error.Fix.TryApply(doc));
    }

    [Fact]
    public async Task IncompletePropertyReceivesAnEditableTemplateAndPreservesMarkdown()
    {
        var doc = new EditorDocument("# \ud83c\udf19\n\n```json\n{\"mo}\n```\nTail");
        int at = doc.GetText().IndexOf('}');
        var request = new CompletionRequest(doc.Snapshot, at);
        var language = Markdown();
        var item = Assert.Single(await language.Completion!.CompleteAsync(request, Stop));
        Assert.Equal("mode", item.Label);
        using var view = new EditorSession(doc);
        view.MoveTo(doc.Snapshot.GetPoint(at));
        Assert.True(request.TryApply(view, item));
        Assert.Equal("dark", view.SelectedText);
        Assert.Equal("# \ud83c\udf19\n\n```json\n{\"mode\": \"dark\"}\n```\nTail", doc.GetText());
        doc.Undo();
        Assert.Equal(request.Snapshot.GetText(), doc.GetText());
        Assert.False(request.TryApply(view, item));
    }

    [Fact]
    public async Task UnknownAndQuotedFencesDoNotActivateInnerSyntax()
    {
        const string text = "`json`\n\n````text\n```json\n{!}\n```\n````\n\n> ~~~json\n> {bad}\n> ~~~\n\n~~~json\n{}\n~~~\n";
        var source = new EditorDocument(text).Snapshot;
        var language = Markdown();
        var analysis = await language.Analyzer!.AnalyzeAsync(source, Stop);
        Assert.Empty(analysis.Diagnostics);
        Assert.Single(analysis.Languages);
        Assert.Equal("JSON", analysis.LanguageAt(text.LastIndexOf('{')));
        Assert.Empty(await language.Completion!.CompleteAsync(new(source, text.IndexOf('!')), Stop));
        Assert.Empty(await language.Completion.CompleteAsync(new(source, text.LastIndexOf('~')), Stop));
    }

    [Theory]
    [InlineData("```json\n\n```", 8)]
    [InlineData("```json\n", 8)]
    [InlineData("```json\n{", 9)]
    public async Task BlankAndUnclosedBlocksOwnTheirInsertionPoint(string text, int at)
    {
        var snapshot = new EditorDocument(text).Snapshot;
        var language = Markdown();
        var analysis = await language.Analyzer!.AnalyzeAsync(snapshot, Stop);
        Assert.Equal("JSON", analysis.LanguageAt(at));
        Assert.NotEmpty(await language.Completion!.CompleteAsync(new(snapshot, at), Stop));
    }

    [Fact]
    public async Task FixCannotCloseItsOwnFenceOrEscapeItsRevision()
    {
        var language = MarkdownLanguage.Create(("guard", new EditorLanguage(new DangerousFix())));
        var snapshot = new EditorDocument("~~~guard\n~~x~\n~~~\nnext").Snapshot;
        var result = await language.Analyzer!.AnalyzeAsync(snapshot, Stop);
        Assert.Null(Assert.Single(result.Diagnostics).Fix);
    }

    private sealed class DangerousFix : ILanguageAnalyzer
    {
        public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken token) =>
            new(new LanguageAnalysis
            {
                Diagnostics = [new Diagnostic(new(2, 1), "Delete x")
                {
                    Fix = new QuickFix("Delete x", snapshot, new TextEdit(new(0, 2), new(0, 3), ""))
                }]
            });
    }

    [Fact]
    public async Task MovingFenceBeforeSlowResponseCannotMutateTheHost()
    {
        var provider = new Delayed();
        var language = MarkdownLanguage.Create(("slow", new EditorLanguage(Completion: provider)));
        var doc = new EditorDocument("~~~slow\n\n~~~");
        using var session = new EditorSession(doc);
        session.MoveTo(new(1, 0));
        var request = new CompletionRequest(doc.Snapshot, 8);
        var task = language.Completion!.CompleteAsync(request, Stop);
        doc.Replace(default, new(0, 7), "~~~text");
        provider.Ready.SetResult();
        var result = Assert.Single(await task);
        Assert.False(request.TryApply(session, result));
        Assert.Empty(await language.Completion.CompleteAsync(new(doc.Snapshot, 8), Stop));
        Assert.Equal("~~~text\n\n~~~", doc.GetText());
    }

    [Fact]
    public async Task CancellingOnePaneDoesNotPoisonAnotherOrBlockCompletion()
    {
        var provider = new FirstCallWaits();
        var language = MarkdownLanguage.Create(("check", new EditorLanguage(provider, provider)));
        var source = new EditorDocument("~~~check\nabc\n~~~").Snapshot;
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        var first = language.Analyzer!.AnalyzeAsync(source, cancelled.Token).AsTask();
        await provider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Stop);
        var second = language.Analyzer.AnalyzeAsync(source, Stop).AsTask();
        var item = Assert.Single(await language.Completion!.CompleteAsync(new(source, 10), Stop));
        Assert.Equal(new TextSpan(10, 0), item.Replacement);
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        var result = await second.WaitAsync(TimeSpan.FromSeconds(5), Stop);
        Assert.Same(result, await language.Analyzer.AnalyzeAsync(source, Stop));
        Assert.Equal(2, provider.Calls);
        Assert.Equal("check", result.LanguageAt(10));
    }

    private sealed class FirstCallWaits : ILanguageAnalyzer, ICompletionProvider
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;

        public async ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken token)
        {
            if (Interlocked.Increment(ref Calls) == 1)
            {
                Started.SetResult();
                await Task.Delay(Timeout.Infinite, token);
            }
            return new();
        }

        public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token) =>
            new(ImmutableArray.Create(new CompletionItem("ok", new(request.Offset, 0), "ok")));
    }

    [Fact]
    public async Task RecursionAndWorkHaveExplicitLimits()
    {
        EditorLanguage? recursive = null;
        recursive = CompositeLanguage.Create((snapshot, _) =>
            new(new(), [new("same", new(snapshot, new(0, snapshot.Length)), recursive!)]), _ => false);
        var source = new EditorDocument("text").Snapshot;
        var result = await recursive.Analyzer!.AnalyzeAsync(source, Stop);
        Assert.Equal(DiagnosticSeverity.Information, Assert.Single(result.Diagnostics).Severity);
        Assert.Empty(await recursive.Completion!.CompleteAsync(new(source, 0), Stop));
        var many = new EditorDocument(string.Concat(Enumerable.Repeat("~~~json\n{}\n~~~\n", 65)));
        result = await Markdown().Analyzer!.AnalyzeAsync(many.Snapshot, Stop);
        Assert.Equal(64, result.Languages.Length);
        Assert.Contains(result.Diagnostics, d => d.Code == "markdown.limit");
    }

    [Fact]
    public async Task OnlyTheSelectedFenceChanges()
    {
        var source = new EditorDocument("~~~json\n{\"mode\":\"Dark\"}\n~~~\n\n~~~json\n{\"mode\":\"Dark\"}\n~~~");
        var analysis = await Markdown().Analyzer!.AnalyzeAsync(source.Snapshot, Stop);
        Assert.Equal(2, analysis.Diagnostics.Length);
        Assert.True(analysis.Diagnostics[1].Fix!.TryApply(source));
        Assert.Contains("Dark", source.GetLine(1));
        Assert.Contains("dark", source.GetLine(5));
        Assert.False(analysis.Diagnostics[0].Fix!.TryApply(source));
    }

    [Fact]
    public void CachedHostLayoutAndFixesDoNotPinAClosedDocument()
    {
        var language = Markdown();
        var refs = OpenAndRelease(language);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(refs.Host.IsAlive);
        Assert.False(refs.Analysis.IsAlive);
        GC.KeepAlive(language);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Host, WeakReference Analysis) OpenAndRelease(EditorLanguage language)
    {
        var source = new EditorDocument("~~~json\n{\"mode\":\"Dark\"}\n~~~").Snapshot;
        var analysis = language.Analyzer!.AnalyzeAsync(source, Stop).Result;
        Assert.NotNull(Assert.Single(analysis.Diagnostics).Fix);
        return (new(source), new(analysis));
    }

    private sealed class Delayed : ICompletionProvider
    {
        public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
        {
            await Ready.Task;
            return [new("late", new(request.Offset, 0), "late")];
        }
    }
}
