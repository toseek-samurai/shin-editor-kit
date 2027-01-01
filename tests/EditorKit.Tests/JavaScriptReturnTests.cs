using System.Text.Json;
using EditorKit.Core;
using EditorKit.JavaScript;

namespace EditorKit.Tests;

public sealed class JavaScriptReturnTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly JavaScriptContext Environment = new(
        [new("request.name", "string") { Required = true }, new("request.discount", "number"),
         new("request.active", "boolean"), new("request.rows", "array"),
         new("request.rows[].id", "integer") { Required = true }],
        [new("orders.fetch", "Page", [], [new("rows", "array") { Required = true },
             new("rows[].id", "integer") { Required = true }, new("rows[].title", "string")], IsAsync: true),
         new("trace.info", "void", [], []) { PreservesBindings = true },
         new("trace.mutate", "void", [], [])]);

    private static IJavaScriptAnalyzer Analyzer(string? expected = null) =>
        Assert.IsAssignableFrom<IJavaScriptAnalyzer>(JavaScriptLanguage.CreateFunctionBody(
            new JavaScriptContext([], parent: Environment)
            {
                OutputSchema = expected == null ? null : JsonElement.Parse(expected)
            }).Analyzer);

    private static JavaScriptOutput Infer(string source) =>
        Assert.IsType<JavaScriptOutput>(Analyzer().InferOutput(new EditorDocument(source).Snapshot, Token));

    private static async Task<Diagnostic[]> Issues(string source, string expected) =>
        [.. (await Analyzer(expected).AnalyzeAsync(new EditorDocument(source).Snapshot, Token)).Diagnostics];

    [Fact]
    public async Task OutputContractSurvivesClosingTheHostDocument()
    {
        JavaScriptContext context;
        using (var document = JsonDocument.Parse("""{"type":"integer"}"""))
            context = new([]) { OutputSchema = document.RootElement };
        var language = JavaScriptLanguage.CreateFunctionBody(context);
        var analysis = await language.Analyzer!.AnalyzeAsync(new EditorDocument("return false;").Snapshot, Token);
        Assert.Equal("js.return.type", Assert.Single(analysis.Diagnostics).Code);
    }

    [Fact]
    public void AnExplicitObserverCanReadAPublishedArrayWithoutErasingItsType()
    {
        var result = Infer("""
            const { rows } = await orders.fetch();
            trace.info('count', rows.length, rows[0].title);
            return rows[0].title;
            """);
        Assert.False(result.Incomplete);
        Assert.Equal("string", result.Schema.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("trace.mutate(rows);")]
    [InlineData("other.info(rows.length);")]
    [InlineData("trace.info(rows.pop());")]
    [InlineData("trace.info(rows[0].title = 22);")]
    [InlineData("trace.info(rows[i++].title);")]
    [InlineData("const trace = local; trace.info(rows);")]
    public void ObserversDoNotTrustNestedEffectsOrShadowedNames(string statement)
    {
        var result = Infer("const {rows} = await orders.fetch();" + statement + "return rows[0].title;");
        Assert.True(result.Incomplete);
    }

    [Fact]
    public void FallthroughKeepsOnlyBindingsFromReachableBranches()
    {
        var result = Infer("""
            const { rows } = await orders.fetch();
            if (request.active) { trace.mutate(rows); return null; }
            return rows[0].id;
            """);
        Assert.False(result.Incomplete);
        Assert.Equal(["null", "integer"], result.Schema.GetProperty("anyOf").EnumerateArray()
            .Select(s => s.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task BranchAssignmentsContributeTheirOwnTypesAndDiagnosticLocations()
    {
        const string code = """
            let result;
            if (request.active) result = { label: request.name };
            else result = { label: 42 };
            return result;
            """;
        var result = Infer(code);
        Assert.False(result.Incomplete);
        Assert.Equal(2, result.Schema.GetProperty("anyOf").GetArrayLength());
        var warning = Assert.Single(await Issues(code, """{"properties":{"label":{"type":"string"}}}"""));
        Assert.Equal("js.return.type", warning.Code);
        Assert.Equal(code.IndexOf("42", StringComparison.Ordinal), warning.Span.Start);
    }

    [Theory]
    [InlineData("let result; if (request.active) result = 42; return result;")]
    [InlineData("let result = 0; if (request.active) result = compute(); return result;")]
    [InlineData("let result = 0; if (request.active) result += 1; return result;")]
    [InlineData("const rows = []; return rows.find(x => x.id);")]
    [InlineData("return unknown.filter(x => x).map(x => x.title);")]
    [InlineData("return request.rows.map(async x => x.id);")]
    [InlineData("return request.rows.map(x => { if (x.id) return x.id; });")]
    [InlineData("return request.rows.map(x => x[request.name]);")]
    [InlineData("return Array.isArray(unknown) ? unknown : [];")]
    [InlineData("return unknown ?? [];")]
    [InlineData("const Promise = custom; const [a] = await Promise.all([orders.fetch()]); return a.rows[0].id;")]
    [InlineData("{ const [request] = await custom.load(); return request.name; }")]
    public void UnprovenTypesStayPartial(string code) => Assert.True(Infer(code).Incomplete);

    [Fact]
    public void NestedStaticDestructuringResolvesRenamedMembers()
    {
        var result = Infer("const {nested: {label: title}} = {nested: {label: request.name}}; return title;");
        Assert.False(result.Incomplete);
        Assert.Equal("string", result.Schema.GetProperty("type").GetString());
    }

    [Fact]
    public void ArrayChainsPreserveTheItemAndIndexThroughAProjection()
    {
        var result = Infer("""
            const { rows } = await orders.fetch();
            const page = (rows ?? []).filter(row => row.id > 0).slice(0, 20);
            const options = page.map(({ id, title }, index) => {
                const text = (title ?? 'untitled').trim();
                return { id, text, rank: index + 1 };
            });
            return { options, title: options.find(x => x.id === 3)?.text ?? '', first: options[0].id,
                     any: options.some(row => row.rank > 1), count: options.length };
            """);
        Assert.False(result.Incomplete);
        var fields = result.Schema.GetProperty("properties");
        Assert.Equal("integer", fields.GetProperty("first").GetProperty("type").GetString());
        Assert.Equal("string", fields.GetProperty("title").GetProperty("type").GetString());
        Assert.Equal("boolean", fields.GetProperty("any").GetProperty("type").GetString());
        Assert.Equal("number", fields.GetProperty("options").GetProperty("items").GetProperty("properties")
            .GetProperty("rank").GetProperty("type").GetString());
        Assert.Contains("title", result.Schema.GetProperty("required").EnumerateArray().Select(v => v.GetString()));
    }

    [Theory]
    [InlineData("return request.rows.filter(x => x.id).map(x => x.id).join(',');", "string")]
    [InlineData("return request.rows.map(x => x.id)[0];", "integer")]
    [InlineData("return request.rows.find(x => x.id > 0)?.id ?? 0;", "number")]
    [InlineData("return request.name.split(',').map(s => s.trim()).slice(1);", "array")]
    [InlineData("return request.active && request.rows.some(row => row.id === 1);", "boolean")]
    [InlineData("return request.name || 'none';", "string")]
    [InlineData("return Array.isArray(request.rows) ? request.rows : [];", "array")]
    [InlineData("if(!request.active) return []; return request.rows.map(r => r.id);", "array")]
    [InlineData("return new Date().toISOString();", "string")]
    [InlineData("return ({'a.b': 1})['a.b'];", "number")]
    public void RecognizesCommonValueExpressions(string code, string type)
    {
        var result = Infer(code);
        Assert.False(result.Incomplete);
        Assert.Equal(type, result.Schema.GetProperty("type").GetString());
    }

    [Fact]
    public void SharedBranchHistoriesCannotGrowAnUnboundedProposal()
    {
        var body = "let value = 1;" +
            string.Concat(Enumerable.Repeat("if (request.active) value = { a: value, b: value };", 50)) +
            "return value;";
        var proposal = Analyzer().InferOutput(new EditorDocument(body).Snapshot, Token);
        Assert.True(proposal == null || proposal.Incomplete);
    }

    [Fact]
    public void EqualNestedShapesAreAttachedToOnlyOneJsonParent()
    {
        var result = Infer("return { rows: [{ id: 1 }, { id: 2 }], flags: [true, false] };");
        Assert.False(result.Incomplete);
        var properties = result.Schema.GetProperty("properties");
        Assert.Equal("object", properties.GetProperty("rows").GetProperty("items").GetProperty("type").GetString());
        Assert.Equal("boolean", properties.GetProperty("flags").GetProperty("items").GetProperty("type").GetString());
    }

    [Fact]
    public void StaticHelpersReceiveArgumentShapesWithoutCapturingTheCallersLocals()
    {
        var result = Infer("""
            function project({id, title}) {
                if (!title) return { key: id, text: 'missing' };
                return { key: id, text: title.trim() };
            }
            const count = values => values.length;
            const { rows } = await orders.fetch();
            const list = rows.map(project);
            return { list, count: count(list) };
            """);
        Assert.False(result.Incomplete);
        var fields = result.Schema.GetProperty("properties");
        Assert.Equal("number", fields.GetProperty("count").GetProperty("type").GetString());
        var items = fields.GetProperty("list").GetProperty("items");
        Assert.Equal("integer", items.GetProperty("properties").GetProperty("key").GetProperty("type").GetString());
        Assert.Equal("string", items.GetProperty("properties").GetProperty("text").GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("const wrap = n => ({value:n}); return wrap(request.name).value;", "string")]
    [InlineData("function step(n) { return n + 1; } return step(10);", "number")]
    [InlineData("const count = request.rows.length; return count;", "number")]
    [InlineData("function safe(n) { return n ?? 0; } return safe(request.discount);", "number")]
    public void SimpleHelpersAndAliasesInferTypes(string script, string expected)
    {
        var result = Infer(script);
        Assert.False(result.Incomplete);
        Assert.Equal(expected, result.Schema.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData("const f = n => f(n); return f(1);")]
    [InlineData("const f = async n => n; return f(1);")]
    [InlineData("function f(x) { return x; } return f(...request.rows);")]
    [InlineData("const value = 1; const f = () => value; { const value = 'x'; return f(); }")]
    [InlineData("const request = other; const f = () => request.name; return f();")]
    [InlineData("const f = x => x; { const f = other; return f(1); }")]
    [InlineData("const f = () => 1; return f;")]
    [InlineData("function f({ id = false }) { return id; } return f(request.rows[0]);")]
    public void DoNotExecuteOrGuessDynamicHelpers(string script) => Assert.True(Infer(script).Incomplete);

    [Fact]
    public void BlockMappingReturnsFromTheCallbackNotTheScript()
    {
        var result = Infer("return request.rows.map(r => { return {key:r.id}; });");
        Assert.False(result.Incomplete);
        Assert.Equal("integer", result.Schema.GetProperty("items").GetProperty("properties")
            .GetProperty("key").GetProperty("type").GetString());
    }

    [Fact]
    public void AFailureHandlerCannotOverwriteTheSuccessPath()
    {
        var result = Infer("""
            let value;
            try { value = request.name; }
            catch (error) { value = false; }
            return value;
            """);
        Assert.False(result.Incomplete);
        Assert.Equal(["string", "boolean"], result.Schema.GetProperty("anyOf").EnumerateArray()
            .Select(v => v.GetProperty("type").GetString()));
    }

    [Fact]
    public void FilteredScalarArraysAndUnionsKeepTheirElementTypes()
    {
        var language = JavaScriptLanguage.CreateFunctionBody(new(
            [new("params.tags", "array | null"), new("params.tags[]", "string")]));
        var snippet = new EditorDocument("""
            const tags = params.tags ?? [];
            return tags.filter(Boolean).map(tag => tag.trim());
            """);
        var result = Assert.IsAssignableFrom<IJavaScriptAnalyzer>(language.Analyzer).InferOutput(snippet.Snapshot, Token);
        Assert.NotNull(result);
        Assert.False(result.Incomplete);
        Assert.Equal("string", result.Schema.GetProperty("items").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ChainedProjectionHighlightsTheValueRatherThanTheCollection()
    {
        const string script = "return request.rows.filter(r => r.id).map(r => ({prop: r.id}));";
        var warning = Assert.Single(await Issues(script, """{"items":{"properties":{"prop":{"type":"boolean"}}}}"""));
        Assert.Equal(script.LastIndexOf("r.id", StringComparison.Ordinal), warning.Span.Start);
        Assert.Equal("js.return.type", warning.Code);
    }

    [Fact]
    public void OnlyStaticDeclaredFunctionsAreReportedOnce()
    {
        var result = Infer("""
            // portal.unknown()
            const ignored = "orders.fetch()";
            await orders.fetch();
            await orders.fetch();
            return {raw: request.unknown, extra: makeValue()};
            """);
        Assert.Equal(["orders.fetch"], result.CallPaths);
        Assert.True(result.Gaps.HasFlag(InferenceGap.Member));
        Assert.True(result.Gaps.HasFlag(InferenceGap.Call));
        Assert.Empty(Infer("const orders = {}; return orders.fetch();").CallPaths);
        Assert.Empty(Infer("return orders[request.name]();").CallPaths);
    }

    [Fact]
    public void ProjectionsCanPreserveStaticSpreadsAndCaughtReturns()
    {
        var result = Infer("""
            const base = {price: Number(request.discount)};
            try { return { ...base, active: Boolean(request.active) }; }
            catch (error) { return null; }
            """);
        Assert.False(result.Incomplete);
        Assert.Equal("number", result.Schema.GetProperty("anyOf")[0].GetProperty("properties")
            .GetProperty("price").GetProperty("type").GetString());
        Assert.True(Infer("return { ...unknown, amount:2 };").Gaps.HasFlag(InferenceGap.DynamicObject));
    }

    [Fact]
    public void SchemaComesFromTheFunctionNotLiteralValuesOrNestedCallbacks()
    {
        var result = Infer("""
            const helper = () => { return { unrelated: true }; };
            const rows = [{id: 1, title:'example'}];
            const amount = 2 * (1 - (request.discount ?? 0));
            return {rows, count: rows.length, title: request.name.toUpperCase(), amount, enabled: amount > 0};
            """);
        Assert.False(result.Incomplete);
        var properties = result.Schema.GetProperty("properties");
        Assert.Equal("number", properties.GetProperty("amount").GetProperty("type").GetString());
        Assert.Equal("string", properties.GetProperty("title").GetProperty("type").GetString());
        Assert.Equal("boolean", properties.GetProperty("enabled").GetProperty("type").GetString());
        Assert.Equal("number", properties.GetProperty("count").GetProperty("type").GetString());
        Assert.Equal(2, properties.GetProperty("rows").GetProperty("items").GetProperty("required").GetArrayLength());
        Assert.DoesNotContain("example", result.Schema.GetRawText());
        Assert.DoesNotContain("unrelated", result.Schema.GetRawText());
    }

    [Fact]
    public void StaticCallsAndProjectedRowsPreserveTypesAndOptionalFields()
    {
        var result = Infer("""
            const { rows } = await orders.fetch();
            return { rows, ids: rows.map(row => ({ key: row.id })), total: rows.length };
            """);
        Assert.False(result.Incomplete);
        var fields = result.Schema.GetProperty("properties");
        var row = fields.GetProperty("rows").GetProperty("items");
        Assert.Equal("id", Assert.Single(row.GetProperty("required").EnumerateArray()).GetString());
        Assert.True(row.GetProperty("properties").TryGetProperty("title", out _));
        Assert.Equal("integer", fields.GetProperty("ids").GetProperty("items")
            .GetProperty("properties").GetProperty("key").GetProperty("type").GetString());
        Assert.Equal("number", fields.GetProperty("total").GetProperty("type").GetString());
    }

    [Fact]
    public async Task ReturnsAreCheckedAtTheirOwnSourceLocations()
    {
        const string code = "if (request.active) return {count: 42}; return {count: 'bad', extra: true};";
        var result = Infer(code);
        Assert.False(result.Incomplete);
        Assert.Equal(2, result.Schema.GetProperty("anyOf").GetArrayLength());
        var issues = await Issues(code, """
            {"type":"object","required":["count"],"additionalProperties":false,"properties":{"count":{"type":"number"}}}
            """);
        Assert.Equal(["js.return.type", "js.return.forbidden"], issues.Select(d => d.Code));
        Assert.All(issues, d => Assert.Equal(DiagnosticSeverity.Warning, d.Severity));
        Assert.Equal("'bad'", code.Substring(issues[0].Span.Start, issues[0].Span.Length));
        Assert.Contains("$.count", issues[0].Message);
        Assert.DoesNotContain("bad", issues[0].Message);
    }

    [Theory]
    [InlineData("return {x:null};", """{"properties":{"x":{"type":["string","null"]}}}""")]
    [InlineData("return {x:4};", """{"type":"object","properties":{"x":{"type":"integer"}}}""")]
    [InlineData("return request.data;", """{"type":"number"}""")]
    [InlineData("return true;", """{"anyOf":[{"type":"object"},{"type":"boolean"}]}""")]
    [InlineData("if(false) return 3; return true ? 'ok' : 1;", """{"type":"string"}""")]
    [InlineData("const rows = request.rows.map(row => ({price:row.id})); return rows;", """{"items":{"properties":{"price":{"type":"number"}}}}""")]
    [InlineData("return {other:1};", """{"patternProperties":{"^o":{}},"additionalProperties":false}""")]
    [InlineData("return { ...unknown };", """{"required":["x"]}""")]
    [InlineData("const x={}; x.id = 1; return x;", """{"required":["id"]}""")]
    [InlineData("return null;", """{"$ref":"#/$defs/loop","$defs":{"loop":{"$ref":"#/$defs/loop"}}}""")]
    [InlineData("return false;", """{"$ref":"https://example.invalid/no-network"}""")]
    [InlineData("const fn=()=>{return false;}; return 42; return 'dead';", """{"type":"number"}""")]
    public async Task UnknownOrCompatibleShapesAreNotErrors(string code, string expected) =>
        Assert.Empty(await Issues(code, expected));

    [Theory]
    [InlineData("return {name:request.name};", """{"required":["id"]}""", "js.return.missing")]
    [InlineData("return {name:request.name};", """{"properties":{"name":{"type":"array"}}}""", "js.return.type")]
    [InlineData("return [1,2,false];", """{"type":"array","items":{"type":"number"}}""", "js.return.type")]
    [InlineData("return 3.5;", """{"type":"integer"}""", "js.return.type")]
    [InlineData("return request.active ? 'ok' : null;", """{"type":"string"}""", "js.return.type")]
    [InlineData("return false;", """{"$ref":"#/$defs/a~1b","$defs":{"a/b":{"type":"string"}}}""", "js.return.type")]
    [InlineData("return (await orders.fetch()).rows[0].id;", """{"type":"boolean"}""", "js.return.type")]
    [InlineData("return request.rows.map(row => ({key:row.id}));", """{"items":{"properties":{"key":{"type":"boolean"}}}}""", "js.return.type")]
    public async Task DefiniteContradictionsAreLocalWarnings(string code, string expected, string diagnostic) =>
        Assert.Equal(diagnostic, Assert.Single(await Issues(code, expected)).Code);

    [Theory]
    [InlineData("return [];")]
    [InlineData("return {price: compute(), active:true};")]
    [InlineData("return [{id:1}, unknown()];")]
    [InlineData("let count = 0; const result = request.rows.map(r => { count = 'changed'; return r; }); return count;")]
    [InlineData("let count = 0; const result = request.rows.map(r => count = 'changed'); return count;")]
    [InlineData("let value = {}; const write = v => v.id = 1; const id = write(value); return value;")]
    [InlineData("return request.rows.filter(row => { row.id = 'text'; return true; });")]
    [InlineData("let x = 0; if (x = 'changed') return x; return false;")]
    [InlineData("let x = 0; try { x = compute(); } catch { return x; } return 1;")]
    [InlineData("return request.rows.filter(row => mutate(row));")]
    [InlineData("const Date = host.Date; return new Date().toISOString();")]
    [InlineData("const Array = other; return Array.isArray([]);")]
    [InlineData("const v = request.rows.find(r => r.id); return v?.other ?? 'text';")]
    [InlineData("const x = 0; return request.rows.map(([x]) => x);")]
    [InlineData("if(request.active) return true;")]
    [InlineData("const f = () => {return 3;};")]
    [InlineData("return {[request.name]: 1};")]
    [InlineData("throw new Error('stop');")]
    [InlineData("return;")]
    public void UnknownBranchesRequireReview(string code) => Assert.True(Infer(code).Incomplete);

    [Fact]
    public async Task IncompleteCodeAndLimitsNeverOfferAnApplicableSchema()
    {
        var service = Analyzer("""{"type":"string"}""");
        var broken = new EditorDocument("return {broken:").Snapshot;
        Assert.Null(service.InferOutput(broken, Token));
        Assert.Equal("js.syntax", Assert.Single((await service.AnalyzeAsync(broken, Token)).Diagnostics).Code);
        Assert.Null(service.InferOutput(new EditorDocument(new string(' ', 65537)).Snapshot, Token));
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => service.InferOutput(broken, stopped.Token));
        var repeated = new EditorDocument(string.Concat(Enumerable.Range(0, 70).Select(i =>
            $"if(request.active) return {i};")) + "return 'done';").Snapshot;
        Assert.Equal(32, (await service.AnalyzeAsync(repeated, Token)).Diagnostics.Length);
    }
}
