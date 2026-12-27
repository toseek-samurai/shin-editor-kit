using EditorKit.Core;
using EditorKit.Json;
using EditorKit.Orbit;

namespace EditorKit.Tests;

public sealed class LanguageAdapterTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    [Fact]
    public async Task HostVocabularyIsScopedAndCopied()
    {
        var catalog = new[] { "Luna", "Europa" };
        var a = OrbitLanguage.Create(catalog);
        catalog[1] = "Terra";
        var b = OrbitLanguage.Create(catalog);
        var source = new EditorDocument("route Demo {\n  from Europa\n  to \n}").Snapshot;
        var request = new CompletionRequest(source, source.GetOffset(new(2, 5)));
        var one = await a.Completion!.CompleteAsync(request, Stop);
        var two = await b.Completion!.CompleteAsync(request, Stop);
        Assert.Equal(["Luna", "Europa"], one.Select(i => i.Label));
        Assert.Equal(["Luna", "Terra"], two.Select(i => i.Label));
        var result = await a.Analyzer!.AnalyzeAsync(source, Stop);
        Assert.Equal("orbit.argument", Assert.Single(result.Diagnostics).Code);
        Assert.Equal(new FoldRange(0, 3), Assert.Single(result.Folds));
        Assert.Equal("Departure station", result.HoverAt(source.GetOffset(new(1, 4))));
        Assert.Contains((await b.Analyzer!.AnalyzeAsync(source, Stop)).Diagnostics, d => d.Code == "orbit.value" && d.Fix == null);
    }

    [Fact]
    public async Task RouteTemplateKeepsLineEndingsAndSelectsName()
    {
        var language = OrbitLanguage.Create("Luna", "Europa");
        using var session = new EditorSession(new("# Example\r\nrou"));
        var doc = session.Document;
        var request = new CompletionRequest(doc.Snapshot, doc.Length);
        session.MoveTo(doc.End);
        var item = Assert.Single(await language.Completion!.CompleteAsync(request, Stop));
        Assert.True(request.TryApply(session, item));
        Assert.Equal("Trip", session.SelectedText);
        Assert.Equal("# Example\r\nroute Trip {\r\n  from Luna\r\n  to Europa\r\n}", doc.GetText());
        Assert.Empty((await language.Analyzer!.AnalyzeAsync(doc.Snapshot, Stop)).Diagnostics);
        session.Undo();
        Assert.Equal(request.Snapshot.GetText(), doc.GetText());
    }

    [Theory]
    [InlineData("route Demo {\n  to luna\n}", "orbit.value", "route Demo {\n  to Luna\n}")]
    [InlineData("route Demo {\r\n  speed 7.8", "orbit.close", "route Demo {\r\n  speed 7.8\r\n}")]
    [InlineData("route Demo {\n  mode DIRECT\n}", "orbit.value", "route Demo {\n  mode direct\n}")]
    [InlineData("[\"a,\",2, \n]", "json.trailing-comma", "[\"a,\",2 \n]")]
    [InlineData("{\"x\":1,}", "json.trailing-comma", "{\"x\":1}")]
    [InlineData("\"DaRk\"", "json.value", "\"dark\"")]
    public async Task SameCorrectionContractForBothLanguages(string source, string code, string expected)
    {
        var language = code.StartsWith("orbit.", StringComparison.Ordinal) ? OrbitLanguage.Create("Terra", "Luna")
            : code == "json.value" ? JsonLanguage.Create("""{"enum":["light","dark"]}""") : JsonLanguage.Create();
        var doc = new EditorDocument(source);
        var analysis = await language.Analyzer!.AnalyzeAsync(doc.Snapshot, Stop);
        var d = Assert.Single(analysis.Diagnostics);
        Assert.Equal(code, d.Code);
        Assert.Same(d, analysis.DiagnosticAt(d.Span.Start));
        Assert.NotNull(d.Fix);
        Assert.True(d.Fix.TryApply(doc));
        Assert.Equal(expected, doc.GetText());
        Assert.Empty((await language.Analyzer.AnalyzeAsync(doc.Snapshot, Stop)).Diagnostics);
        doc.Undo();
        Assert.Equal(source, doc.GetText());
        Assert.False(d.Fix.TryApply(doc));
    }

    [Fact]
    public async Task NoGuessWhenCorrectionIsAmbiguous()
    {
        var language = JsonLanguage.Create("""{"enum":["Dark","dark"]}""");
        var result = await language.Analyzer!.AnalyzeAsync(new EditorDocument("\"DARK\"").Snapshot, Stop);
        Assert.Null(Assert.Single(result.Diagnostics).Fix);
    }

    [Fact]
    public async Task SameRevisionReusesAnalysisWithoutMixingEqualVersionNumbers()
    {
        var json = JsonLanguage.Create();
        var a = new EditorDocument("{\"a\":3,}").Snapshot;
        var b = new EditorDocument("{\"a\":3}").Snapshot;
        var first = await json.Analyzer!.AnalyzeAsync(a, Stop);
        Assert.Same(first, await json.Analyzer.AnalyzeAsync(a, Stop));
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await json.Analyzer.AnalyzeAsync(a, stop.Token));
        var work = Enumerable.Range(0, 64).Select(i => Task.Run(async () =>
        {
            var snapshot = i % 2 == 0 ? a : b;
            var result = await json.Analyzer.AnalyzeAsync(snapshot, Stop);
            if (snapshot == a) Assert.Same(a, Assert.Single(result.Diagnostics).Fix!.Snapshot);
            else Assert.Empty(result.Diagnostics);
        }, Stop));
        await Task.WhenAll(work);
    }

    [Fact]
    public void HistoryDoesNotRetainPastAnalysesOrPinClosedDocuments()
    {
        var language = JsonLanguage.Create();
        var document = new EditorDocument("[1,]");
        var pinned = document.Snapshot;
        var old = AnalyzeAndRelease(language, document);
        document.Replace(new(0, 1), new(0, 2), "2");
        var current = AnalyzeAndRelease(language, document);
        Collect();
        Assert.True(document.CanUndo);
        Assert.True(old.Snapshot.IsAlive);
        Assert.False(old.Analysis.IsAlive);
        Assert.True(current.Analysis.IsAlive);
        GC.KeepAlive(pinned);
        GC.KeepAlive(document);
        var closed = AnalyzeAndRelease(language);
        Collect();
        Assert.False(closed.Analysis.IsAlive);
        Assert.False(closed.Snapshot.IsAlive);
        GC.KeepAlive(language);

        static void Collect()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static (WeakReference Analysis, WeakReference Snapshot) AnalyzeAndRelease(EditorLanguage language, EditorDocument? document = null)
    {
        document ??= new("[3,]");
        var analysis = language.Analyzer!.AnalyzeAsync(document.Snapshot, Stop).Result;
        return (new(analysis), new(document.Snapshot));
    }

    [Fact]
    public async Task IncrementalLexingAgreesWithFreshAdapterAcrossEditsAndUndo()
    {
        var language = JsonLanguage.Create();
        var doc = new EditorDocument("[\r\n" + string.Join(",\r\n",
            Enumerable.Repeat("  {\"key\":\"abc\",\"id\":123}", 240)) + "\r\n]");
        var random = new Random(8251);
        string[] changes = ["x", "xy", "", "\\", "\"", "\n", "\r\n", "\r", "\u591c", "\ud83d\ude80", "\": null, \"z"];
        for (int i = 0; i < 180; i++)
        {
            var snapshot = doc.Snapshot;
            var fresh = JsonLanguage.Create();
            var expected = await fresh.Analyzer!.AnalyzeAsync(snapshot, Stop);
            var actual = await language.Analyzer!.AnalyzeAsync(snapshot, Stop);
            Assert.Equal(expected.Tokens.AsSpan(), actual.Tokens.AsSpan());
            Assert.Equal(expected.Folds.AsSpan(), actual.Folds.AsSpan());
            Assert.Equal(expected.Diagnostics.Select(d => (d.Span, d.Code, d.Message)),
                actual.Diagnostics.Select(d => (d.Span, d.Code, d.Message)));
            var request = new CompletionRequest(snapshot, snapshot.Length - 2);
            var suggestions = await fresh.Completion!.CompleteAsync(request, Stop);
            var reused = await language.Completion!.CompleteAsync(request, Stop);
            Assert.Equal(suggestions.AsSpan(), reused.AsSpan());
            if (i % 2 == 1) doc.Undo();
            else
            {
                int line = random.Next(1, 241);
                int column = random.Next(0, doc.GetLineLength(line));
                doc.Replace(new(line, column), new(line, column + 1), changes[random.Next(changes.Length)]);
            }
        }
    }

    [Fact]
    public async Task InvalidatedScansDoNotCorruptEarlierResults()
    {
        var json = JsonLanguage.Create();
        var previous = await json.Analyzer!.AnalyzeAsync(new EditorDocument("[1,2]").Snapshot, Stop);
        var nested = await json.Analyzer.AnalyzeAsync(new EditorDocument("""[{"a":{"a":1}},{"a":{"a":2}}]""").Snapshot, Stop);
        Assert.Empty(nested.Diagnostics);
        Assert.Equal(4, nested.Tokens.Count(t => t.Kind == TokenKind.Property));
        Assert.Equal([new TextSpan(1, 1), new TextSpan(3, 1)], previous.Tokens.Select(t => t.Span));
    }
}
