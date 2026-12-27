using System.Collections.Immutable;
using EditorKit.Core;
using EditorKit.JavaScript;
using EditorKit.Sql;

namespace EditorKit.Tests;

public sealed class SqlTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;
    private const string MissingKey = "NO_INDEX_FOR_FILTER";
    private static readonly SqlTable Products = new("products",
        [new("id", "bigint"), new("tenant", "int"), new("title", "text", "Display title"), new("price", "numeric")], "app")
    {
        Indexes = [new("pk", ["id"]), new("tenant_price", ["tenant", "price"])]
    };
    private static readonly SqlTable Orders = new("orders", [new("id"), new("product_id")], "app")
    {
        Indexes = []
    };
    private static readonly SqlCatalog Catalog = new(SqlDialect.PostgreSql, [Products, Orders])
    {
        DefaultSchema = "app", IsComplete = true, Parameters = [new("productId", "bigint")]
    };

    private static async Task<LanguageAnalysis> Analyze(string text, SqlCatalog? catalog = null) =>
        await SqlLanguage.Create(catalog ?? Catalog).Analyzer!.AnalyzeAsync(new EditorDocument(text).Snapshot, Stop);

    private static async Task<ImmutableArray<CompletionItem>> Complete(string marked, SqlCatalog? catalog = null)
    {
        int at = marked.IndexOf('|');
        var doc = new EditorDocument(marked.Remove(at, 1));
        return await SqlLanguage.Create(catalog ?? Catalog).Completion!.CompleteAsync(new(doc.Snapshot, at), Stop);
    }

    [Theory]
    [InlineData("p.title = 'blue'", 1)]
    [InlineData("p.id = :productId::bigint", 0)]
    [InlineData("p.price > :min", 1)]
    [InlineData("price >= 5", 1)]
    [InlineData("price >= 5 AND tenant = 2", 0)]
    [InlineData("p.tenant = 2 AND (p.price <= 100)", 0)]
    [InlineData("p.tenant > 2 AND p.price > 20", 1)]
    [InlineData("p.tenant = 2 OR p.price = 10", 0)]
    [InlineData("lower(p.title) = 'text'", 0)]
    [InlineData("1 = p.price", 1)]
    [InlineData("p.price = 5 and /* p.id */ p.id = 3", 1)]
    [InlineData("p.price = 1 and p.tenant = 2 and p.title = 'and'", 1)]
    public async Task Direct_predicates_use_ordered_keys_but_do_not_claim_a_plan(string where, int count)
    {
        string text = "SELECT p.id FROM app.products AS p WHERE " + where;
        var analysis = await Analyze(text);
        Assert.Equal(count, analysis.Diagnostics.Length);
        foreach (var diagnostic in analysis.Diagnostics)
        {
            Assert.Equal(MissingKey, diagnostic.Code);
            Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
            Assert.Null(diagnostic.Fix);
            Assert.Contains(text[diagnostic.Span.Start..diagnostic.Span.End], new[] { "price", "title" });
        }
    }

    [Fact]
    public async Task Join_aliases_and_ambiguous_columns_do_not_share_equality_evidence()
    {
        const string join = "SELECT p.id FROM products p JOIN orders o ON o.product_id = p.id WHERE id = 42";
        var problem = Assert.Single((await Analyze(join)).Diagnostics);
        Assert.Equal(MissingKey, problem.Code);
        Assert.Equal(join.IndexOf("product_id", StringComparison.Ordinal), problem.Span.Start);
        const string self = "SELECT a.id FROM products a JOIN products b ON b.id=a.id WHERE a.tenant = 2 AND b.price = 5";
        Assert.Equal(MissingKey, Assert.Single((await Analyze(self)).Diagnostics).Code);
    }

    [Fact]
    public async Task Index_advice_requires_known_physical_simple_keys()
    {
        const string sql = "select p.id from products p where p.id = 1";
        async Task<int> Count(SqlTable table) =>
            (await Analyze(sql, Catalog with { Tables = [table] })).Diagnostics.Length;
        Assert.Equal(0, await Count(Products with { Indexes = null }));
        Assert.Equal(1, await Count(Products with { Indexes = [] }));
        Assert.Equal(0, await Count(Products with { IsPhysical = false, Indexes = [] }));
        Assert.Equal(1, await Count(Products with { Indexes = [new("invalid", ["id"], IsUsable: false)] }));
        Assert.Equal(0, await Count(Products with { Indexes = [new("partial", [], IsSimpleBTree: false)] }));
        Assert.Empty((await Analyze("select p.id from products p where p.title='x'", Catalog with { AdviseIndexes = false })).Diagnostics);
    }

    [Fact]
    public async Task Missing_metadata_is_not_a_missing_object()
    {
        const string sql = "select x.id from missing x";
        Assert.Equal("sql.table", Assert.Single((await Analyze(sql)).Diagnostics).Code);
        Assert.Empty((await Analyze(sql, Catalog with { IsComplete = false })).Diagnostics);
        Assert.Empty((await Analyze("select p.unknown from products p", Catalog with
        {
            Tables = [Products with { ColumnsComplete = false }]
        })).Diagnostics);
        var ambiguous = Catalog with { DefaultSchema = null, Tables = [Products, Products with { Schema = "billing" }] };
        Assert.Empty(await Complete("select p.| from products p", ambiguous));
        Assert.Empty((await Analyze("select p.id from products p where p.price = 9", ambiguous)).Diagnostics);
    }

    [Fact]
    public async Task Context_and_spelling_are_specific_to_each_host()
    {
        var item = Assert.Single(await Complete("select p.ti| from app.products p"));
        Assert.Equal("title", item.Label);
        Assert.Equal("text", item.Detail);
        Assert.Contains("Display title", item.Description);
        Assert.Equal("app.products", Assert.Single(await Complete("select * from prod|")).InsertText);
        Assert.Equal("products", Assert.Single(await Complete("select * from app.prod|")).InsertText);
        Assert.Equal("productId", Assert.Single(await Complete("select * from products where id = :pro|")).InsertText);
        Assert.Empty(await Complete("select 'p.|' from products p"));
        Assert.Empty(await Complete("select p.id from products p -- p.|"));
        var special = Catalog with { Tables = [new("Products", [new("Display Name")], "app")] };
        Assert.Equal("\"Display Name\"", Assert.Single(await Complete("select p.| from \"Products\" p", special)).InsertText);
        Assert.Empty((await Analyze("select p.\"Display Name\" from \"Products\" p", special)).Diagnostics);
        Assert.Equal("sql.table", Assert.Single((await Analyze("select p.id from products p", special)).Diagnostics).Code);
    }

    [Fact]
    public async Task ClickHouse_final_and_prewhere_do_not_enable_Postgres_advice()
    {
        var catalog = Catalog with { Dialect = SqlDialect.ClickHouse };
        Assert.Equal("price", Assert.Single(await Complete("select products.pr| from products FINAL", catalog)).Label);
        const string text = "select p.title from app.products AS p FINAL PREWHERE p.price > 0 WHERE p.title='test'";
        Assert.Empty((await Analyze(text, catalog)).Diagnostics);
        Assert.Equal("sql.column", Assert.Single((await Analyze(text.Replace("p.price", "p.Price"), catalog)).Diagnostics).Code);
        Assert.Equal("price", Assert.Single(await Complete("select p.pr| from app.products as p FINAL", catalog)).InsertText);
    }

    [Theory]
    [InlineData("p.id = :id AND p.tenant = 1 AND p.title = 'x'", 0)]
    [InlineData("p.id = :id AND p.title = 'x'", 1)]
    [InlineData("p.id = p.tenant AND p.tenant = 1 AND p.title = 'x'", 1)]
    public async Task Only_a_full_unique_key_bound_to_values_suppresses_other_filters(string where, int expected)
    {
        var table = Products with { Indexes = [new("primary", ["id", "tenant"], IsUnique: true)] };
        var analysis = await Analyze("select p.id from products p where " + where, Catalog with { Tables = [table] });
        Assert.Equal(expected, analysis.Diagnostics.Length);
    }

    [Theory]
    [InlineData(SqlDialect.PostgreSql, "select p.*, count(*), 2 * 3 from products p", 1)]
    [InlineData(SqlDialect.PostgreSql, "select count(*), 'select *' from products p", 0)]
    [InlineData(SqlDialect.ClickHouse, "select * from products FINAL prewhere id = 5", 1)]
    public async Task Optional_wildcard_rule_uses_projection_nodes(SqlDialect dialect, string text, int count)
    {
        var input = new EditorDocument(text).Snapshot;
        var lang = SqlLanguage.Create(Catalog with { Dialect = dialect }, new ExplicitColumnsValidator());
        var result = await lang.Analyzer!.AnalyzeAsync(input, Stop);
        Assert.Equal(count, result.Diagnostics.Length);
        if (count == 0) return;
        Assert.Equal("sql.wildcard", Assert.Single(result.Diagnostics).Code);
        Assert.Equal(new TextSpan(text.IndexOf('*'), 1), result.Diagnostics[0].Span);
    }

    [Fact]
    public async Task The_same_snapshot_cannot_share_columns_between_catalogs()
    {
        const string input = "select p. from products p";
        var request = new CompletionRequest(new EditorDocument(input).Snapshot, input.IndexOf('.') + 1);
        var first = SqlLanguage.Create(Catalog);
        var other = SqlLanguage.Create(Catalog with
        {
            DefaultSchema = "store",
            Tables = [new SqlTable("products", [new("sku", "text")], "store")]
        });
        Assert.DoesNotContain((await first.Analyzer!.AnalyzeAsync(request.Snapshot, Stop)).Diagnostics,
            problem => problem.Code == "sql.column");
        Assert.Contains(await first.Completion!.CompleteAsync(request, Stop), item => item.Label == "title");
        Assert.Equal("sku", Assert.Single(await other.Completion!.CompleteAsync(request, Stop)).Label);
        Assert.DoesNotContain(await first.Completion.CompleteAsync(request, Stop), item => item.Label == "sku");
    }

    [Fact]
    public async Task ClickHouse_custom_rules_see_prewhere_but_no_postgres_warnings()
    {
        const string text = "select p.id from products p final prewhere p.price > 5";
        var sql = SqlLanguage.Create(Catalog with { Dialect = SqlDialect.ClickHouse }, new PriceRule());
        var analysis = await sql.Analyzer!.AnalyzeAsync(new EditorDocument(text).Snapshot, Stop);
        Assert.Equal("host.price", Assert.Single(analysis.Diagnostics).Code);
    }

    [Fact]
    public async Task Completion_does_not_wait_for_an_inflight_validator()
    {
        using var rule = new PendingRule();
        var language = SqlLanguage.Create(Catalog, rule);
        var snapshot = new EditorDocument("select p.title from products p").Snapshot;
        var analysis = Task.Run(async () => await language.Analyzer!.AnalyzeAsync(snapshot, Stop), Stop);
        try
        {
            await rule.Started.Task.WaitAsync(TimeSpan.FromSeconds(5), Stop);
            var items = await Task.Run(async () =>
                    await language.Completion!.CompleteAsync(new(snapshot, 11), Stop), Stop)
                .WaitAsync(TimeSpan.FromSeconds(3), Stop);
            Assert.Equal("title", Assert.Single(items).Label);
        }
        finally
        {
            rule.Release.Set();
            await analysis;
        }
    }

    private sealed class PendingRule : ISqlValidator, IDisposable
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Release = new();

        public IEnumerable<Diagnostic> Validate(SqlValidationContext context, CancellationToken token)
        {
            Started.SetResult();
            Release.Wait(token);
            return [];
        }

        public void Dispose() => Release.Dispose();
    }

    private sealed class PriceRule : ISqlValidator
    {
        public IEnumerable<Diagnostic> Validate(SqlValidationContext context, CancellationToken token)
        {
            foreach (var filter in context.Filters)
                if (filter.Column.Name == "price")
                    yield return new(filter.Range, "Use the tenant scope.", DiagnosticSeverity.Information) { Code = "host.price" };
        }
    }

    [Fact]
    public async Task Custom_rule_and_index_advice_project_to_the_original_JS_without_evaluating_holes()
    {
        const string script = "const q = sql`SELECT p.id FROM products p WHERE p.price > ${limit}`;";
        var source = new EditorDocument(script).Snapshot;
        var sql = SqlLanguage.Create(Catalog, new PriceRule());
        var js = JavaScriptLanguage.Create("sql", sql);
        var analysis = await js.Analyzer!.AnalyzeAsync(source, Stop);
        Assert.Equal([MissingKey, "host.price"], analysis.Diagnostics.Select(d => d.Code));
        Assert.All(analysis.Diagnostics, d => Assert.Equal("price", script[d.Span.Start..d.Span.End]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await sql.Analyzer!.AnalyzeAsync(source, new CancellationToken(true)));
    }
}
