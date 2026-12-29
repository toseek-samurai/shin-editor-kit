using EditorKit.Core;
using EditorKit.JavaScript;

namespace EditorKit.Tests;

public sealed class JavaScriptReferenceTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly EditorLanguage Language = JavaScriptLanguage.CreateFunctionBody(new(
        [new("request", "object") { AdditionalProperties = false },
         new("request.name", "string", "Display name"), new("request.rate", "number"), new("request.date", "string"),
         new("request.rows", "array"), new("request.rows[]", "object") { AdditionalProperties = false },
         new("request.rows[].amount", "number"),
         new("request.extra", "object") { AdditionalProperties = true },
         new("request.extra.id", "number"),
         new("headers", "object") { AdditionalProperties = false },
         new("headers", "string") { Key = "x-id" }])
        { CheckHostReferences = true });

    [Theory]
    [InlineData("return request.nmae;", "js.member", "return request.name;")]
    [InlineData("return request?.nam;", "js.member", "return request?.name;")]
    [InlineData("return requst.name;", "js.name", "return request.name;")]
    [InlineData("return headers['x-od'];", "js.member", "return headers[\"x-id\"];")]
    [InlineData("return request.rows[0].amont;", "js.member", "return request.rows[0].amount;")]
    public async Task UnambiguousSpellingHasOneRevisionBoundFix(string source, string code, string expected)
    {
        var document = new EditorDocument(source);
        var report = await Language.Analyzer!.AnalyzeAsync(document.Snapshot, Token);
        var issue = Assert.Single(report.Diagnostics);
        Assert.Equal(DiagnosticSeverity.Warning, issue.Severity);
        Assert.Equal(code, issue.Code);
        Assert.NotNull(issue.Fix);
        Assert.True(issue.Fix.TryApply(document));
        Assert.Equal(expected, document.GetText());
        Assert.False(issue.Fix.TryApply(document));
        Assert.Empty((await Language.Analyzer.AnalyzeAsync(document.Snapshot, Token)).Diagnostics);
        document.Undo();
        Assert.Equal(source, document.GetText());
    }

    [Theory]
    [InlineData("return request.extra.other;")]
    [InlineData("return request[dynamicKey];")]
    [InlineData("return request.toString();")]
    [InlineData("return lookup.name;")]
    [InlineData("return requst.unknown;")]
    [InlineData("return data.map(request => request.nmae);")]
    [InlineData("function f({ request }) { return request.nmae; }")]
    [InlineData("function f() { return request.nmae; var request; }")]
    [InlineData("{ const request = {}; request.nmae; }")]
    [InlineData("try { work(); } catch (request) { request.nmae; }")]
    [InlineData("const {request} = args; return request.nmae;")]
    [InlineData("request.nmae = 2; return request.nmae;")]
    [InlineData("return request.rows[i].amont;")]
    [InlineData("return 'request.nmae'; // requst.name")]
    public async Task DoesNotGuessHostAccess(string source)
    {
        var report = await Language.Analyzer!.AnalyzeAsync(new EditorDocument(source).Snapshot, Token);
        Assert.Empty(report.Diagnostics);
    }

    [Fact]
    public async Task HoverDescribesARealMemberAndAmbiguousSpellingHasNoFix()
    {
        var document = new EditorDocument("return [request.name, request.late];");
        var report = await Language.Analyzer!.AnalyzeAsync(document.Snapshot, Token);
        Assert.Contains(report.Tokens, t => t.Hover == "name: string\nDisplay name");
        Assert.Null(Assert.Single(report.Diagnostics).Fix);
    }

    [Fact]
    public async Task FunctionParametersNeverOfferTheHostRecordButAnAliasStillCan()
    {
        var nested = new EditorDocument("return list.map(request => request.").Snapshot;
        Assert.Empty(await Language.Completion!.CompleteAsync(new(nested, nested.Length), Token));
        var alias = new EditorDocument("const row = request; return row.").Snapshot;
        Assert.Contains(await Language.Completion.CompleteAsync(new(alias, alias.Length), Token), item => item.Label == "name");
    }

    [Fact]
    public async Task OpenRecordsCanSupplyOtherRequiredFieldsButStillCheckKnownValues()
    {
        var context = new JavaScriptContext([
            new("payload", "object") { AdditionalProperties = true },
            new("payload.amount", "number") { Required = true }])
        {
            OutputSchema = System.Text.Json.JsonElement.Parse("""
                {"type":"object","properties":{"amount":{"type":"string"}},"required":["id"]}
                """)
        };
        var code = new EditorDocument("return payload;");
        var analyzer = JavaScriptLanguage.CreateFunctionBody(context).Analyzer!;
        var report = await analyzer.AnalyzeAsync(code.Snapshot, Token);
        Assert.Equal("js.return.type", Assert.Single(report.Diagnostics).Code);
    }

    [Fact]
    public async Task ChecksAreOptInAndBounded()
    {
        var standard = JavaScriptLanguage.CreateFunctionBody(new([new("request", "object") { AdditionalProperties = false }]));
        var document = new EditorDocument(string.Concat(Enumerable.Repeat("request.other;", 100)));
        Assert.Empty((await standard.Analyzer!.AnalyzeAsync(document.Snapshot, Token)).Diagnostics);
        Assert.Equal(32, (await Language.Analyzer!.AnalyzeAsync(document.Snapshot, Token)).Diagnostics.Length);
        var oversized = new EditorDocument(new string(' ', 65537));
        var info = Assert.Single((await Language.Analyzer.AnalyzeAsync(oversized.Snapshot, Token)).Diagnostics);
        Assert.Equal("js.limit", info.Code);
        Assert.Equal(DiagnosticSeverity.Information, info.Severity);
    }
}
