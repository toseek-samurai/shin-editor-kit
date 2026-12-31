using EditorKit.Core;
using EditorKit.JavaScript;

namespace EditorKit.Tests;

public sealed partial class TypeScriptOutputTests
{
    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task HostContractsAreAdvisoryAndScopedToTheBody()
    {
        using var service = new TypeScriptLanguageService(() => Create(new Dictionary<string,string>
        {
            ["host.d.ts"] = "type RunTask = <T>(f:()=>T | PromiseLike<T>) => Promise<Awaited<T>>;"
        }));
        var ctx = new JavaScriptContext([
            new("db.run", "function") { AmbientType = "RunTask", Required = true },
            new("bus.send", "function") { Required = true }
        ]);
        var policy = new TypeScriptHostRules
        {
            ReservedIdentifiers = ["fetch", "Function"],
            ForbiddenProperties = ["constructor", "prototype"],
            ForbiddenPaths = ["Object.defineProperty"],
            DirectCalls = [new("db.run") { ArgumentCount = 1 },
                new("bus.send") { RequireAwait = true, LiteralFirstArgument = true,
                    ArgumentCount = 2, DistinctNameLimit = 1 }]
        };
        var body = service.CreateFunctionBody(ctx, new() { HostRules = policy });
        async Task<LanguageAnalysis> Analyze(string code) =>
            await body.Analyzer!.AnalyzeAsync(new EditorDocument(code).Snapshot, Token);
        var clean = await Analyze("""
            type Function = { fetch: string };
            const v = { fetch(){ return 'fetch()'; } }; v.fetch();
            { const bus = {value: 1}; bus.value; }
            const n: number = await db.run<number>(async () => 1);
            await bus.send('ready' as const, {n});
            """);
        Assert.Empty(clean.Diagnostics);
        foreach (var (source, expected) in new[]
        {
            ("const fetch = 1;", "host.identifier"),
            ("void Object['prototype'];", "host.property"),
            ("Object.defineProperty({}, 'a', {});", "host.property"),
            ("const d = db;", "host.direct"),
            ("db['run'](() => 1);", "host.direct"),
            ("db.run(...[()=>1] as const);", "host.arguments"),
            ("bus.send('done', {});", "host.await"),
            ("const name = 'ok'; await bus.send(name, {});", "host.literal"),
            ("await bus.send('a', {}); await bus.send('b', {});", "host.limit")
        })
            Assert.Contains((await Analyze(source)).Diagnostics, d => d.Code == expected);

        // Reusing the same language service and identical text must not reuse the policy.
        var unbound = service.CreateFunctionBody(ctx);
        var snapshot = new EditorDocument("const fetch = 1;").Snapshot;
        Assert.Empty((await unbound.Analyzer!.AnalyzeAsync(snapshot, Token)).Diagnostics);
        Assert.Contains((await Analyze("const fetch = 1;")).Diagnostics, d => d.Code == "host.identifier");
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task IncrementalDiagnosticsDoNotLeakBetweenRevisionsAndUseUtf16Offsets()
    {
        using var service = new TypeScriptLanguageService(() => Create());
        var language = service.CreateFunctionBody(new([]));
        const string prefix = "const label = '\U0001F600';\r\n\tconst a = '\U0001F600';\u2028const ";
        // Start clean, then change the type without changing the document length.
        foreach (var value in new[] { "'ok'", "true", "'ok'", "1", "'ok'", "false", "'ok'" })
        {
            var source = new EditorDocument(prefix + "value: string = " + value + ";").Snapshot;
            var result = await language.Analyzer!.AnalyzeAsync(source, Token);
            if (value == "'ok'") Assert.Empty(result.Diagnostics);
            else
            {
                var issue = Assert.Single(result.Diagnostics);
                Assert.Equal("TS2322", issue.Code);
                Assert.Equal(new TextSpan(prefix.Length, 5), issue.Span);
            }
        }
        foreach (var code in new[] { "new URL('a')", "document.title", "process.env" })
        {
            var report = await language.Analyzer!.AnalyzeAsync(new EditorDocument(code).Snapshot, Token);
            Assert.Contains(report.Diagnostics, d => d.Code is "TS2304" or "TS2584" or "TS2591" or "TS2580");
        }
    }
}
