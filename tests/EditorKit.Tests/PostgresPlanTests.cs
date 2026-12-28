using EditorKit.Core;
using EditorKit.Sql;

namespace EditorKit.Tests;

public sealed class PostgresPlanTests
{
    private static readonly SqlCatalog Catalog = new(SqlDialect.PostgreSql,
        [new SqlTable("items", [new("id"), new("parent")], "store")]) { DefaultSchema = "store" };
    private const string Query = "SELECT p.id FROM store.items p JOIN items c ON c.parent = p.id WHERE c.id > 2";
    private const string Plan = """
        [{"Plan":{"Node Type":"Nested Loop","Total Cost":123.75,"Plan Rows":42,"Plans":[
          {"Node Type":"Index Scan","Index Name":"by_id","Relation Name":"items","Alias":"p"},
          {"Node Type":"Seq Scan","Schema":"store","Relation Name":"items","Alias":"c","Plan Rows":85,
           "Parallel Aware":true,"Filter":"redacted-expression"}
        ]}}]
        """;
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_estimate_binds_the_exact_source_in_a_self_join_without_retaining_filter_values()
    {
        var snapshot = new EditorDocument(Query).Snapshot;
        var plan = PostgresPlan.Parse(snapshot, Catalog, Plan, Token);
        Assert.Equal([0, 1, 1], plan.Nodes.Select(n => n.Depth));
        Assert.Equal(123.75, plan.Nodes[0].TotalCost);
        Assert.Equal("by_id", plan.Nodes[1].Index);
        Assert.Null(plan.Nodes[1].EstimatedRows);
        Assert.True(plan.Nodes[2].ParallelAware);
        Assert.DoesNotContain("redacted-expression", string.Join(";", plan.Nodes));
        var analysis = await SqlLanguage.Create(Catalog, plan).Analyzer!.AnalyzeAsync(snapshot, Token);
        var issue = Assert.Single(analysis.Diagnostics);
        Assert.Equal("PG_FILTERED_SEQ_SCAN", issue.Code);
        Assert.Equal(DiagnosticSeverity.Information, issue.Severity);
        Assert.Equal(Query.LastIndexOf("items", StringComparison.Ordinal), issue.Span.Start);
        Assert.Contains("85", issue.Message);
        Assert.Null(issue.Fix);
    }

    [Fact]
    public async Task Results_never_follow_equal_text_undo_or_a_replacement_catalog()
    {
        var doc = new EditorDocument(Query);
        var original = doc.Snapshot;
        var plan = PostgresPlan.Parse(original, Catalog, Plan, Token);
        var validator = SqlLanguage.Create(Catalog, plan).Analyzer!;
        Assert.True(plan.IsCurrent(original, Catalog));
        Assert.False(plan.IsCurrent(original, Catalog with { }));
        Assert.Empty((await SqlLanguage.Create(Catalog with { }, plan).Analyzer!.AnalyzeAsync(original, Token)).Diagnostics);
        Assert.Empty((await validator.AnalyzeAsync(new EditorDocument(Query).Snapshot, Token)).Diagnostics);
        doc.Replace(default, default, " ");
        doc.Undo();
        Assert.False(plan.IsCurrent(doc.Snapshot, Catalog));
        Assert.Empty((await validator.AnalyzeAsync(doc.Snapshot, Token)).Diagnostics);
    }

    [Theory]
    [InlineData("store", "other")]
    [InlineData("items", "other")]
    [InlineData("Seq Scan", "Index Only Scan")]
    [InlineData("Filter", "Output")]
    [InlineData("\"c\"", "\"unrelated\"")]
    public async Task Unmatched_or_unfiltered_scans_do_not_warn(string before, string after)
    {
        var snapshot = new EditorDocument(Query).Snapshot;
        var plan = PostgresPlan.Parse(snapshot, Catalog, Plan.Replace(before, after), Token);
        Assert.Empty((await SqlLanguage.Create(Catalog, plan).Analyzer!.AnalyzeAsync(snapshot, Token)).Diagnostics);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{},{}]")]
    [InlineData("[{\"Plan\": {\"Node Type\":\"Seq Scan\", \"Actual Rows\":2}}]")]
    [InlineData("[{\"Plan\": {\"Node Type\":\"Scan\", \"Plan Rows\":-2}}]")]
    [InlineData("[{\"Plan\": {\"Node Type\":\"A\", \"Node Type\":\"B\"}}]")]
    [InlineData("[{\"Plan\": {\"Node Type\":\"Scan\", \"Plans\":{}}}]")]
    [InlineData("[{\"Plan\": {\"Node Type\":\"Scan\", \"Total Cost\":1e900}}]")]
    [InlineData("{")]
    public void Reject_invalid_or_executed_plans(string value)
    {
        Assert.Throws<FormatException>(() => PostgresPlan.Parse(new EditorDocument().Snapshot, Catalog, value, Token));
    }

    [Fact]
    public void Enforce_dialect_size_depth_node_count_and_cancellation()
    {
        var snapshot = new EditorDocument().Snapshot;
        Assert.Throws<ArgumentException>(() => PostgresPlan.Parse(snapshot, Catalog with { Dialect = SqlDialect.ClickHouse }, Plan, Token));
        Assert.Throws<FormatException>(() => PostgresPlan.Parse(snapshot, Catalog, new string(' ', 1 << 20) + Plan, Token));
        const string leaf = """{"Node Type":"Result"}""";
        string Branch(string children) => """{"Node Type":"Append","Plans":[""" + children + "]}";
        string Wrap(string tree) => "[{\"Plan\":" + tree + "}]";
        string deep = leaf;
        for (int i = 0; i < 32; i++) deep = Branch(deep);
        Assert.Throws<FormatException>(() => PostgresPlan.Parse(snapshot, Catalog, Wrap(deep), Token));
        Assert.Throws<FormatException>(() => PostgresPlan.Parse(snapshot, Catalog,
            Wrap(Branch(string.Join(",", Enumerable.Repeat(leaf, 512)))), Token));
        Assert.Throws<OperationCanceledException>(() => PostgresPlan.Parse(snapshot, Catalog, Plan, new(true)));
    }
}
