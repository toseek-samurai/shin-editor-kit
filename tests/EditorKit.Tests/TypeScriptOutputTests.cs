using System.Text.Json;
using EditorKit.Core;
using EditorKit.JavaScript;

namespace EditorKit.Tests;

public sealed partial class TypeScriptOutputTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
#if EDITORKIT_BUNDLED_TYPESCRIPT
    public static bool Configured => true;
    private static TypeScriptOutputProvider Create(IReadOnlyDictionary<string, string>? extra = null) =>
        TypeScriptRuntime.CreateProvider(extra);

    [Fact]
    public async Task PackagedTypesAreAvailableOnlyOnRequest()
    {
        const string ambient = """
            declare const util: Pick<typeof import("lodash"), "orderBy">;
            declare const calendar: typeof import("dayjs");
            """;
        var provider = TypeScriptRuntime.CreateProvider(
            new Dictionary<string, string> { ["host.d.ts"] = ambient }, "lodash", "dayjs");
        var document = new EditorDocument("""
            const rows = util.orderBy([{id:3, title:"sample"}], ["id"]);
            return {rows, timestamp:calendar().toISOString()};
            """);
        var output = await provider.InferAsync(document.Snapshot, new([]), Token);
        Assert.NotNull(output);
        Assert.False(output.Incomplete);
        var fields = output.Schema.GetProperty("properties");
        var row = fields.GetProperty("rows").GetProperty("items").GetProperty("properties");
        Assert.Equal("number", row.GetProperty("id").GetProperty("type").GetString());
        Assert.Equal("string", fields.GetProperty("timestamp").GetProperty("type").GetString());
        Assert.Throws<ArgumentException>(() => TypeScriptRuntime.CreateProvider(null, "missing"));
    }

    [Theory]
    [InlineData("node")]
    [InlineData("tsc")]
    [InlineData("lib.d.ts")]
    public void ChangedRuntimeIsRejectedBeforeStartingTheChecker(string file)
    {
        var node = Path.Combine(AppContext.BaseDirectory, "EditorKit-TypeScript",
            OperatingSystem.IsWindows() && file != "lib.d.ts" ? file + ".exe" : file);
        var original = node + "." + Path.GetRandomFileName();
        // Swap the directory entry in the disposable consumer, never write through a link.
        File.Move(node, original);
        try
        {
            using (File.Open(node, FileMode.CreateNew, FileAccess.Write)) { }
            Assert.Throws<InvalidDataException>(() => TypeScriptRuntime.CreateProvider());
        }
        finally
        {
            File.Move(original, node, overwrite: true);
        }
    }

    [Fact]
    public void UnexpectedDeclarationInvalidatesThePackagedRuntime()
    {
        // Only built in the disposable package consumer. Do not modify any restored file.
        var directory = Path.Combine(AppContext.BaseDirectory, "EditorKit-TypeScript", "common", "lib");
        var extra = Path.Combine(directory, Path.GetRandomFileName() + ".d.ts");
        using (File.Open(extra, FileMode.CreateNew, FileAccess.Write)) { }
        try
        {
            Assert.Throws<InvalidDataException>(() => TypeScriptRuntime.CreateProvider());
        }
        finally
        {
            File.Delete(extra);
        }
    }
#else
    private static string? Node => Environment.GetEnvironmentVariable("EDITORKIT_TEST_NODE");
    private static string? Compiler => Environment.GetEnvironmentVariable("EDITORKIT_TEST_TYPESCRIPT");
    public static bool Configured => Node != null || Compiler != null;
    private static TypeScriptOutputProvider Create(IReadOnlyDictionary<string, string>? extra = null) =>
        new(Node!, Compiler!, extra ?? new Dictionary<string, string>());
#endif
    private const string Optional = "Requires explicit trusted Node and TypeScript paths.";

    [Fact]
    public void AnExecutableNameIsNeverSearchedOnPath() =>
        Assert.Throws<ArgumentException>(() => new TypeScriptOutputProvider("node", "typescript.js"));

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task ExplicitIndexesArePreservedBesideKnownPropertiesIncludingArrayRows()
    {
        var provider = Create();
        var context = new JavaScriptContext([
            new("input", "object") { AdditionalProperties = true },
            new("input.rows", "array") { Required = true },
            new("input.rows[]", "object") { AdditionalProperties = true },
            new("input.rows[].key", "string") { Required = true },
            new("input.closed", "object") { Required = true, AdditionalProperties = false },
            new("input.closed.enabled", "boolean") { Required = true }
        ]);
        var result = await provider.InferAsync(new EditorDocument("return input;").Snapshot, context, Token);
        Assert.NotNull(result);
        Assert.True(result.Incomplete);
        Assert.Empty(result.Schema.GetProperty("additionalProperties").EnumerateObject());
        var fields = result.Schema.GetProperty("properties");
        var row = fields.GetProperty("rows").GetProperty("items");
        Assert.Equal("string", row.GetProperty("properties").GetProperty("key").GetProperty("type").GetString());
        Assert.Empty(row.GetProperty("additionalProperties").EnumerateObject());
        Assert.False(fields.GetProperty("closed").TryGetProperty("additionalProperties", out _));
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task NullableOpenRecordsRetainBothAlternativesAndStayIncomplete()
    {
        var provider = Create();
        var context = new JavaScriptContext([new("input.rows", "array") { Required = true },
            new("input.rows[].extra", "object | null")]);
        var result = await provider.InferAsync(new EditorDocument("return input.rows;").Snapshot, context, Token);
        Assert.NotNull(result);
        Assert.True(result.Incomplete);
        var row = result.Schema.GetProperty("items");
        var options = row.GetProperty("properties").GetProperty("extra").GetProperty("anyOf").EnumerateArray().ToArray();
        Assert.Contains(options, option => option.GetProperty("type").GetString() == "null");
        var record = Assert.Single(options, option => option.GetProperty("type").GetString() == "object");
        Assert.Empty(record.GetProperty("additionalProperties").EnumerateObject());
        Assert.False(row.TryGetProperty("required", out _));
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task TrustedVirtualTypesReplaceOnlyTheirOwnGlobals()
    {
        var libraries = new Dictionary<string, string>
        {
            ["node_modules/@types/dashboard/index.d.ts"] =
                "export function first<T>(rows: readonly T[]): T; export function hidden(): number;",
            ["globals.d.ts"] = """declare const helpers: Pick<typeof import("dashboard"), "first">;"""
        };
        var service = Create(libraries);
        libraries.Clear();
        var source = new EditorDocument("return {id: helpers.first([{id:2}]).id, blocked: helpers.hidden()};");
        var result = await service.InferAsync(source.Snapshot, new([new("helpers.first","function")]), Token);
        Assert.NotNull(result);
        var fields = result.Schema.GetProperty("properties");
        Assert.Equal("number", fields.GetProperty("id").GetProperty("type").GetString());
        Assert.Empty(fields.GetProperty("blocked").EnumerateObject());
        Assert.True(result.Incomplete);
    }

    [Theory(Skip = Optional, SkipUnless = nameof(Configured))]
    [InlineData("/root.d.ts")]
    [InlineData("../outside.d.ts")]
    [InlineData("lib/lib.es2023.d.ts")]
    [InlineData("plugin.js")]
    public void LibraryNamesAreRelativeDeclarationFilesOnly(string path) =>
        Assert.Throws<ArgumentException>(() => Create(
            new Dictionary<string, string> { [path] = "" }));

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task InfersTransformedResponseWithNoExpectedOutputBias()
    {
        var context = new JavaScriptContext([new("request.region", "string") { Required = true }],
            [new("api.list", "Reply", [], [
                new("rows", "array") { Required = true },
                new("rows[].id", "integer") { Required = true },
                new("rows[].text", "string | null")], IsAsync: true)])
        {
            OutputSchema = JsonElement.Parse("""{"type":"string","description":"not a source of type information"}""")
        };
        var snippet = new EditorDocument("""
            const { rows } = await api.list();
            const region = request.region;
            const selected = rows.filter(row => row.id > 0)
                .map(row => ({value: row.id, label: (row.text ?? region).trim()}));
            return {selected, count: selected.length, title: region};
            """);
        var service = Create();
        var result = await service.InferAsync(snippet.Snapshot, context, Token);
        Assert.NotNull(result);
        Assert.False(result.Incomplete);
        var fields = result.Schema.GetProperty("properties");
        var row = fields.GetProperty("selected").GetProperty("items").GetProperty("properties");
        Assert.Equal("number", row.GetProperty("value").GetProperty("type").GetString());
        Assert.Equal("string", row.GetProperty("label").GetProperty("type").GetString());
        Assert.Equal("string", fields.GetProperty("title").GetProperty("type").GetString());
        Assert.Equal("number", fields.GetProperty("count").GetProperty("type").GetString());
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task EmptyExitOnlyBorrowsItemsFromAnotherArrayAlternative()
    {
        var provider = Create();
        var context = new JavaScriptContext([new("input.ready", "boolean") { Required = true }]);
        async Task<JavaScriptOutput> Infer(string source) =>
            Assert.IsType<JavaScriptOutput>(await provider.InferAsync(new EditorDocument(source).Snapshot, context, Token));
        var result = await Infer("if (!input.ready) return []; return [{count: 3}];");
        Assert.False(result.Incomplete);
        Assert.Equal("number", result.Schema.GetProperty("items").GetProperty("properties")
            .GetProperty("count").GetProperty("type").GetString());
        Assert.True((await Infer("return [];")).Incomplete);
        Assert.True((await Infer("if (!input.ready) return []; return 1;")).Incomplete);
        Assert.True((await Infer("if (!input.ready) return [unknown()]; return [1];")).Incomplete);
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task AnImplicitAnyParameterIsNotAProvenOutputType()
    {
        var source = new EditorDocument("const name = row => row.name; return name({name:'demo'});");
        var result = await Create().InferAsync(source.Snapshot, new([]), Token);
        Assert.NotNull(result);
        Assert.True(result.Incomplete);
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task NeverExecutesSourceAndDoesNotInventATypeForADynamicCall()
    {
        var service = Create();
        var source = new EditorDocument("while (true) {} return {ok:true, data:unresolved()};");
        var result = await service.InferAsync(source.Snapshot, new([]), Token);
        Assert.NotNull(result);
        Assert.True(result.Incomplete);
        Assert.Equal("boolean", result.Schema.GetProperty("properties").GetProperty("ok").GetProperty("type").GetString());
        Assert.Null(await service.InferAsync(new EditorDocument("return {").Snapshot, new([]), Token));
    }

    [Fact(Skip = Optional, SkipUnless = nameof(Configured))]
    public async Task CancellationDoesNotFallBackToAnUnreviewedSchema()
    {
        var service = Create();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var pending = service.InferAsync(new EditorDocument("return true;").Snapshot, new([]), cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }
}
