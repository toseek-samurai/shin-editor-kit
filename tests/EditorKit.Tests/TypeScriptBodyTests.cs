using System.Text.Json;
using EditorKit.Core;
using EditorKit.JavaScript;

namespace EditorKit.Tests;

public sealed partial class TypeScriptOutputTests
{
    [Fact]
    public void OutputTypeUsesTypeScriptCasingEvenForCaseInsensitiveHostDictionaries()
    {
        using var service = new TypeScriptLanguageService(() => throw new InvalidOperationException());
        var schemas = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
        {
            ["Reply"] = JsonElement.Parse("""{"type":"string"}""")
        };
        Assert.Throws<ArgumentException>(() =>
            service.CreateFunctionBody(new([]), new() { Schemas = schemas, OutputType = "reply" }));
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task FunctionBodyOwnsItsSchemaAfterTheHostReleasesTheDocument()
    {
        using var service = new TypeScriptLanguageService(() => Create());
        EditorLanguage language;
        using (var document = JsonDocument.Parse("""{"type":"string"}"""))
        {
            var schemas = new Dictionary<string, JsonElement> { ["Reply"] = document.RootElement };
            language = service.CreateFunctionBody(new([]), new() { Schemas = schemas, OutputType = "Reply" });
            schemas.Clear();
        }
        var analysis = await language.Analyzer!.AnalyzeAsync(new EditorDocument("return 42;").Snapshot, Token);
        Assert.Contains(analysis.Diagnostics, issue => issue.Code == "TS2322");
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task NamedArgumentsRespectNonEmptyArraysNullableElementsAndGuardScope()
    {
        var trusted = new Dictionary<string, string>
        {
            ["guard.d.ts"] = "declare function hasRows<T>(rows: T[]): rows is [T, ...T[]];"
        };
        using var service = new TypeScriptLanguageService(() => Create(trusted));
        var options = new TypeScriptBodyOptions
        {
            Schemas = new Dictionary<string, JsonElement>
            {
                ["Input"] = JsonElement.Parse("""
                    {"type":"object","required":["ids","names","labels"],"properties":{
                      "ids":{"type":"array","minItems":3,"items":{"type":"integer"}},
                      "names":{"type":"array","minItems":0,"items":{"type":"string"}},
                      "labels":{"type":"array","minItems":1,"items":{"type":"string","nullable":true}}
                    }}
                    """),
                ["Api.Codes"] = JsonElement.Parse("""
                    {"type":"array","minItems":1,"items":{"type":"string","enum":["A","B"]}}
                    """)
            }
        };
        var language = service.CreateFunctionBody(new([new("input","Input")],
            [new("api.run","void",[new("codes",[]) { SchemaType = "Api.Codes" }],[])]), options);
        async Task<LanguageAnalysis> Check(string code) =>
            await language.Analyzer!.AnalyzeAsync(new EditorDocument(code).Snapshot, Token);
        var valid = await Check("""
            if (!hasRows(input.names)) return;
            input.names[0].trim();
            input.ids[0].toFixed();
            input.labels[0]?.trim();
            api.run(["A","B"]);
            """);
        Assert.Empty(valid.Diagnostics);
        foreach (var code in new[] { "api.run([]);", "api.run(['C']);", "input.names[0].trim();",
            "input.ids[1].toFixed();", "input.labels[0].trim();" })
            Assert.Contains((await Check(code)).Diagnostics, d => d.Severity == DiagnosticSeverity.Error);

        using var isolated = new TypeScriptLanguageService(() => Create());
        var other = isolated.CreateFunctionBody(new([]));
        var missing = await other.Analyzer!.AnalyzeAsync(new EditorDocument("hasRows([]);").Snapshot, Token);
        Assert.Contains(missing.Diagnostics, d => d.Code == "TS2304");
    }

    private static EditorLanguage Typed(TypeScriptLanguageService service)
    {
        var types = new Dictionary<string,JsonElement>
        {
            ["Input"] = JsonElement.Parse("""{"type":"object","properties":{"name":{"type":"string"},"note":{"type":"string"}},"required":["name"],"additionalProperties":false}"""),
            ["Output"] = JsonElement.Parse("""{"type":"object","properties":{"message":{"type":"string"}},"required":["message"]}""")
        };
        return service.CreateFunctionBody(new([new("input","Input")],
            [new("lib.run","string",[new("data",[new("name","string"){Required=true}])],[],true)]),
            new() { Schemas = types, OutputType = "Output", Restricted = true });
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task TypedBodySharesDeclarationsAndMapsDiagnosticsToOriginalUtf16()
    {
        using var service = new TypeScriptLanguageService(() => Create());
        var editor = Typed(service);
        var provider = Assert.IsType<TypeScriptBody>(editor.Analyzer);
        const string source = "const who: Input[\"name\"] = input.name.trim();\r\nreturn { message: who } satisfies Output;";
        var snapshot = new EditorDocument(source).Snapshot;
        var report = await provider.AnalyzeAsync(snapshot, Token);
        Assert.Empty(report.Diagnostics);
        Assert.Contains(report.Tokens, t => t.Kind == TokenKind.Type && t.Span.Start == source.IndexOf("Input", StringComparison.Ordinal));
        Assert.All(report.Tokens, t => Assert.True(t.Span.Fits(snapshot.Length)));
        var inferred = await provider.InferAsync(snapshot, Token);
        Assert.NotNull(inferred);
        Assert.Equal("string", inferred.Schema.GetProperty("properties").GetProperty("message").GetProperty("type").GetString());
        var use = source.LastIndexOf("who", StringComparison.Ordinal);
        var target = await provider.GetTargetsAsync(snapshot, use, Token);
        Assert.Equal(new TextSpan(6,3), target?.Definition);
        const string invalid = "const s = '\U0001F680';\nreturn { message: 123 } satisfies Output;";
        var bad = await provider.AnalyzeAsync(new EditorDocument(invalid).Snapshot, Token);
        Assert.Contains(bad.Diagnostics, d => d.Span.Start == invalid.IndexOf("message",StringComparison.Ordinal));
        Assert.All(bad.Diagnostics, d => Assert.True(d.Span.Fits(invalid.Length)));
        var strict = await provider.AnalyzeAsync(new EditorDocument("return { message: input.note.trim() + [1][0].toString() };").Snapshot, Token);
        Assert.Equal(2, strict.Diagnostics.Length);
        var forbidden = await provider.AnalyzeAsync(new EditorDocument("// @ts-ignore\nreturn {message:document.title};").Snapshot, Token);
        Assert.Contains(forbidden.Diagnostics, d => d.Code == "TS0");
        var malformed = await provider.AnalyzeAsync(new EditorDocument("const s: string = 'missing").Snapshot, Token);
        Assert.NotEmpty(malformed.Diagnostics);
        Assert.NotEmpty(malformed.Tokens);
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task LargeCatalogKeepsLastEntryAndHandlesCallsAndBindingChanges()
    {
        using var service = new TypeScriptLanguageService(() => Create());
        TypeScriptBody Bind(string type)
        {
            var functions = Enumerable.Range(0, 1500).Select(i => new JavaScriptFunction(
                $"catalog.accounts.section{i}.fetchRecord", "object",
                [new("input", [new("value","number"){Required=true}]),
                 new("options", [new("timeout","number"), new("region","string"), new("headers","object")], Optional:true)],
                [new("value",type){Required=true},new("meta.status","number"),new("meta.more","boolean")], IsAsync:true));
            var labels = Enumerable.Range(0,1500).Select(i =>
                new JavaScriptMember($"catalog.accounts.section{i}", "record"){Required=true});
            return Assert.IsType<TypeScriptBody>(service.CreateFunctionBody(new(labels,functions)).Analyzer);
        }
        var numbers = Bind("number");
        var strings = Bind("string");
        var text = new EditorDocument("const n: number = (await catalog.accounts.section1499.fetchRecord({value:1})).value; return n;").Snapshot;
        async Task CheckNumbers()
        {
            var check = await numbers.AnalyzeAsync(text,Token);
            Assert.NotEmpty(check.Tokens);
            Assert.Empty(check.Diagnostics);
        }
        await CheckNumbers();
        var prefix = new EditorDocument("catalog.accounts.section1499.fe").Snapshot;
        Assert.Contains(await numbers.CompleteAsync(new(prefix,prefix.Length),Token), item => item.Label=="fetchRecord");
        Assert.Equal("catalog.accounts.section1499.fetchRecord", Assert.Single(await numbers.CallsAsync(text,Token)).Function.Path);
        await CheckNumbers();
        Assert.Contains((await strings.AnalyzeAsync(text,Token)).Diagnostics, d => d.Code=="TS2322");
        await CheckNumbers();
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task TypedCompletionsAndStaticCallsRespectContextChangesAndCancellation()
    {
        using var service = new TypeScriptLanguageService(() => Create());
        var editor = Typed(service);
        var provider = Assert.IsType<TypeScriptBody>(editor.Analyzer);
        const string prefix = "const name: string = input.na";
        var snapshot = new EditorDocument(prefix).Snapshot;
        var items = await provider.CompleteAsync(new(snapshot, snapshot.Length), Token);
        var name = Assert.Single(items, i => i.Label == "name");
        Assert.Equal(new TextSpan(snapshot.Length - 2,2), name.Replacement);
        var other = service.CreateFunctionBody(new([new("input.named","boolean")]));
        var next = await other.Completion!.CompleteAsync(new(snapshot, snapshot.Length), Token);
        Assert.DoesNotContain(next, i => i.Label == "name");
        Assert.Contains(next, i => i.Label == "named");
        var call = new EditorDocument("const x: string = await lib.run(").Snapshot;
        Assert.Contains("name", (await provider.GetSignatureAsync(call,call.Length,Token))!.Label);
        var text = new EditorDocument("const x: string = await lib.run({name:'test'}); { const lib = {run(){}}; lib.run(); } // lib.run()").Snapshot;
        Assert.Equal("lib.run", Assert.Single(await provider.CallsAsync(text,Token)).Function.Path);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.AnalyzeAsync(text, cancel.Token).AsTask());
        var after = await provider.AnalyzeAsync(new EditorDocument("return {message: input.name};").Snapshot,Token);
        Assert.Empty(after.Diagnostics);
    }
}
