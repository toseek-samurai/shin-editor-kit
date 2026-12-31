using System.Text.Json;
using EditorKit.Core;
using EditorKit.JavaScript;

namespace EditorKit.Tests;

public sealed partial class TypeScriptOutputTests
{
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
