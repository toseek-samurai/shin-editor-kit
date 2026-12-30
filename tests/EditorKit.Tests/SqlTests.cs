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

    private static SqlNameLookup? Lookup(string sql, SqlCatalog? catalog = null)
    {
        var snapshot = new EditorDocument(sql.Replace("|", "")).Snapshot;
        var sqlLanguage = SqlLanguage.Create(catalog ?? new SqlCatalog(SqlDialect.PostgreSql, []));
        var provider = Assert.IsAssignableFrom<ISqlCompletionProvider>(sqlLanguage.Completion);
        return provider.GetLookup(new(snapshot, sql.IndexOf('|')), Stop);
    }

    [Theory]
    [InlineData("select * from prod|ucts", "prod", null, null, "products")]
    [InlineData("select * from Sales.pr|", "pr", "sales", null, "Sales.pr")]
    [InlineData("select * from x join \"Sales.1\".|", "", "Sales.1", null, "\"Sales.1\".")]
    [InlineData("select p.na|me from \"Sales\".\"Orders\" p", "na", "Sales", "Orders", "name")]
    [InlineData("select p.| from orders p join cart c on p.id=c.id", "", null, "orders", "")]
    [InlineData("with x as (select p.| from raw.orders p) select * from x", "", "raw", "orders", "")]
    [InlineData("select * from orders where pr|", "pr", null, "orders", "pr")]
    [InlineData("select 1 union all select p.| from shop.prices p", "", "shop", "prices", "")]
    public void Catalog_lookup_uses_the_current_block_and_physical_name(string sql, string prefix,
        string? schema, string? table, string replacement)
    {
        var lookup = Assert.IsType<SqlNameLookup>(Lookup(sql));
        Assert.Equal((prefix, schema, table), (lookup.Prefix, lookup.Schema, lookup.Table));
        Assert.Equal(replacement, sql.Replace("|", "").Substring(lookup.Replacement.Start, lookup.Replacement.Length));
    }

    [Theory]
    [InlineData("select 1 -- from prod|")]
    [InlineData("select 'from foo|'")]
    [InlineData("select * from sales /* note */ .pr|")]
    [InlineData("select :account| from accounts")]
    [InlineData("select a.| from users a join orders a on true")]
    [InlineData("select x.| from (select id from users) x")]
    [InlineData("with x as (select id from users) select x.| from x")]
    [InlineData("select p.| from generate_series(1,2) p")]
    [InlineData("select x.| from users y")]
    [InlineData("select 1; select p.| from products p")]
    public void Catalog_lookup_does_not_guess_a_table(string sql) => Assert.Null(Lookup(sql));

    [Theory]
    [InlineData(SqlDialect.PostgreSql, "'unfinished", TokenKind.String)]
    [InlineData(SqlDialect.PostgreSql, "'a''b\r\n:session.user.", TokenKind.String)]
    [InlineData(SqlDialect.PostgreSql, "E'unfinished", TokenKind.String)]
    [InlineData(SqlDialect.PostgreSql, "e'last\\", TokenKind.String)]
    [InlineData(SqlDialect.PostgreSql, "U&'unfinished", TokenKind.String)]
    [InlineData(SqlDialect.PostgreSql, "\"identifier", TokenKind.String)]
    [InlineData(SqlDialect.PostgreSql, "$tag$unfinished", TokenKind.String)]
    [InlineData(SqlDialect.PostgreSql, "$$unfinished", TokenKind.String)]
    [InlineData(SqlDialect.ClickHouse, "'unfinished", TokenKind.String)]
    [InlineData(SqlDialect.ClickHouse, "\u0060identifier", TokenKind.String)]
    [InlineData(SqlDialect.ClickHouse, "/* unfinished", TokenKind.Comment)]
    public async Task IncompleteSqlPreservesColorsWithoutValidatingAPrefix(SqlDialect dialect, string tail, TokenKind kind)
    {
        const string prefix = "SELECT :session.user.id, 42\r\nFROM absent WHERE name = ";
        var catalog = Catalog with { Dialect = dialect, Parameters = [new("session.user.id")] };
        var result = await Analyze(prefix + tail, catalog);
        Assert.Equal("sql.literal", Assert.Single(result.Diagnostics).Code);
        Assert.Contains(result.Tokens, t => t.Kind == TokenKind.Keyword && t.Span.Start == 0);
        Assert.Contains(result.Tokens, t => t.Kind == TokenKind.Number);
        Assert.Equal(kind, result.Tokens[^1].Kind);
        Assert.Equal(new TextSpan(prefix.Length, tail.Length), result.Tokens[^1].Span);
        Assert.Contains(await Complete("SELECT :session.user.|, " + tail, catalog), c => c.Label == "id");
        Assert.Empty(await Complete(prefix + tail + " :session.user.|", catalog));
        Assert.Null(Lookup("select * from pro| where title = " + tail, catalog));
    }

    [Fact]
    public async Task EditingJsonKeysRestoresCompletionWithoutChangingTheSnapshot()
    {
        const string sql = "SELECT title->>'e' FROM products WHERE tenant = :ctx.brand.code";
        var language = SqlLanguage.Create(Catalog with { Parameters = [new("ctx.brand.code")] });
        var doc = new EditorDocument(sql);
        int quote = sql.LastIndexOf('\'');
        int caret = sql.IndexOf("brand", StringComparison.Ordinal);
        var before = doc.Snapshot;
        await CheckComplete();
        doc.Replace(before.GetPoint(quote), before.GetPoint(quote + 1), "");
        var pending = await language.Analyzer!.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.Equal("sql.literal", Assert.Single(pending.Diagnostics).Code);
        Assert.Equal(new TextSpan(quote - 2, doc.Snapshot.Length - quote + 2), pending.Tokens[^1].Span);
        Assert.Empty(await language.Completion!.CompleteAsync(new(doc.Snapshot, caret - 1), Stop));
        doc.Undo();
        await CheckComplete();
        Assert.Equal(sql, before.GetText());

        async Task CheckComplete()
        {
            var snapshot = doc.Snapshot;
            Assert.Empty((await language.Analyzer!.AnalyzeAsync(snapshot, Stop)).Diagnostics);
            var hint = Assert.Single(await language.Completion!.CompleteAsync(new(snapshot, caret), Stop));
            Assert.Equal("brand", hint.Label);
            Assert.Equal(new TextSpan(caret, "brand".Length), hint.Replacement);
            Assert.Same(snapshot, doc.Snapshot);
            Assert.Equal(sql, snapshot.GetText());
        }
    }

    [Theory]
    [InlineData("->>", "'key'", TokenKind.String)]
    [InlineData("->> ", "'key'", TokenKind.String)]
    [InlineData("->>", "0", TokenKind.Number)]
    [InlineData("->> ", "12", TokenKind.Number)]
    [InlineData("->>'list'->>", "10", TokenKind.Number)]
    [InlineData("->'obj'->>\r\n", "'key'", TokenKind.String)]
    [InlineData("->>\n", "'e'", TokenKind.String)]
    [InlineData("->>/* json */", "'it''s'", TokenKind.String)]
    [InlineData("->>", "E'key'", TokenKind.String)]
    [InlineData("->>", "U&'key'", TokenKind.String)]
    [InlineData("#>>", "'{key}'", TokenKind.String)]
    [InlineData("->", "'key'", TokenKind.String)]
    public async Task JsonOperatorsKeepOperandAndFollowingPredicateSpans(string op, string operand, TokenKind kind)
    {
        string prefix = "SELECT (p.title" + op;
        string sql = prefix + operand + ")::text FROM products p WHERE p.title = 'x'";
        var result = await Analyze(sql);
        Assert.Contains(result.Tokens, t => t.Kind == kind && t.Span == new TextSpan(prefix.Length, operand.Length));
        var issue = Assert.Single(result.Diagnostics);
        Assert.Equal(MissingKey, issue.Code);
        Assert.Equal(new TextSpan(sql.LastIndexOf("title", StringComparison.Ordinal), 5), issue.Span);
    }

    [Fact]
    public async Task ArrowsInQuotedNamesCommentsAndStringsStayInert()
    {
        const string sql = "SELECT 'x->>y', 1 FROM \"p->>e\" -->> 'ignored";
        var result = await Analyze(sql, Catalog with { Tables = [Products with { Name = "p->>e" }] });
        Assert.Empty(result.Diagnostics);
        var literal = Assert.Single(result.Tokens, t => t.Kind == TokenKind.String);
        Assert.Equal("'x->>y'", sql.Substring(literal.Span.Start, literal.Span.Length));
        var comment = Assert.Single(result.Tokens, t => t.Kind == TokenKind.Comment);
        Assert.Equal("-->> 'ignored", sql.Substring(comment.Span.Start, comment.Span.Length));
    }

    [Fact]
    public async Task ClosedEscapedLiteralsPreserveOffsetsAndSemanticChecks()
    {
        const string text = "SELECT E'first', 'value', U&'valid', 'menu&', 3 FROM absent -- note";
        var result = await Analyze(text);
        Assert.Equal("sql.table", Assert.Single(result.Diagnostics).Code);
        Assert.Equal(["E'first'", "'value'", "U&'valid'", "'menu&'"], result.Tokens.Where(t => t.Kind == TokenKind.String)
            .Select(t => text.Substring(t.Span.Start, t.Span.Length)).ToArray());
        var comment = Assert.Single(result.Tokens, t => t.Kind == TokenKind.Comment);
        Assert.Equal(new TextSpan(text.IndexOf("--", StringComparison.Ordinal), 7), comment.Span);
        Assert.All(result.Tokens, t => Assert.True(t.Span.Fits(text.Length)));
    }

    [Fact]
    public async Task EscapedLiteralHandlingDoesNotChangeQuotedIdentifiers()
    {
        const string identifier = "E'test";
        var source = "SELECT 1 FROM \"E'test\" WHERE id = E'123'";
        var result = await Analyze(source, Catalog with { Tables = [Products with { Name = identifier }] });
        Assert.Empty(result.Diagnostics);
    }

    [Fact]
    public async Task CompletingALiteralRestoresSemanticAnalysisOnTheSameAdapter()
    {
        var language = SqlLanguage.Create(Catalog);
        var document = new EditorDocument("SELECT * FROM absent WHERE name = 'unfinished");
        var before = document.Snapshot;
        var first = await language.Analyzer!.AnalyzeAsync(before, Stop);
        Assert.Equal("sql.literal", Assert.Single(first.Diagnostics).Code);
        var end = before.GetPoint(before.Length);
        document.Replace(end, end, "'");
        var second = await language.Analyzer.AnalyzeAsync(document.Snapshot, Stop);
        Assert.Equal("sql.table", Assert.Single(second.Diagnostics).Code);
        Assert.Equal("sql.literal", Assert.Single(first.Diagnostics).Code);
        Assert.Equal("sql.limit", Assert.Single((await Analyze(new string(' ', 65_536) + "'")).Diagnostics).Code);
    }

    [Fact]
    public void OnlyCompleteMetadataCanEstablishMissingIndexes()
    {
        var known = new SqlIndexMetadata("pk", ["id"], "btree", true, false, false, true);
        Assert.True(Assert.Single(SqlIndex.FromMetadata([known], true)!.Value).IsUnique);
        Assert.Empty(SqlIndex.FromMetadata([], true)!.Value);
        Assert.Null(SqlIndex.FromMetadata([], false));
        foreach (var uncertain in new[] { known with { Method = "hash" }, known with { Expression = true },
                     known with { Partial = null }, known with { Valid = false }, known with { Keys = [] } })
            Assert.Null(SqlIndex.FromMetadata([known, uncertain], true));
        Assert.Equal("Primary key / NOT NULL", SqlColumn.FromMetadata("id", "uuid", true, true, false).Description);
    }

    [Fact]
    public async Task DottedParametersAreHostDefinedAndNotTableLookups()
    {
        int calls = 0;
        var language = SqlLanguage.CreateWithLookup(new SqlCatalog(SqlDialect.PostgreSql, [])
        {
            Parameters = [new("session.workspace.id", "uuid") { Description = "Selected workspace" }, new("limit")]
        }, (_, _) => { calls++; return new([]); });
        foreach (var line in new[] { "select ':session.workspace.'", "select 1 -- :session.workspace.",
                     "select 1::session.workspace.", "select :session.unknown." })
            Assert.Empty(await language.Completion!.CompleteAsync(new(new EditorDocument(line).Snapshot, line.Length)
                { IsExplicit = true }, Stop));

        const string source = "select :session.workspace.iD::uuid";
        int at = source.IndexOf("iD", StringComparison.Ordinal);
        var field = Assert.Single(await language.Completion!.CompleteAsync(new(new EditorDocument(source).Snapshot, at + 1)
            { IsExplicit = true }, Stop));
        Assert.Equal("id", field.Label);
        Assert.Equal("Selected workspace", field.Description);
        Assert.Equal(new TextSpan(at, 2), field.Replacement);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task LookupIsExplicitAndCannotOfferAnExpressionAsAnIdentifier()
    {
        var requests = new List<SqlNameRequest>();
        var language = SqlLanguage.CreateWithLookup(new SqlCatalog(SqlDialect.PostgreSql, []), (query, _) =>
        {
            requests.Add(query);
            return new([new("Title", "\"Title\"", "text"), new("Total", "Total + 1", "int")]);
        });
        var text = new EditorDocument("select t.T from \"Test.DB\".items t").Snapshot;
        var request = new CompletionRequest(text, 10);
        Assert.Empty(await language.Completion!.CompleteAsync(request, Stop));
        Assert.Empty(requests);
        var result = Assert.Single(await language.Completion.CompleteAsync(request with { IsExplicit = true }, Stop));
        Assert.Equal(new SqlNameRequest("T", "\"Test.DB\".\"items\""), Assert.Single(requests));
        Assert.Equal("\"Title\"", result.InsertText);
    }

    [Theory]
    [InlineData(SqlDialect.PostgreSql, "\"East.1\".Products", "East.1", "products")]
    [InlineData(SqlDialect.PostgreSql, "\"Sales\"\"A\".\"Order\"", "Sales\"A", "Order")]
    [InlineData(SqlDialect.ClickHouse, "\u0060East.1\u0060.\u0060Table\u0060", "East.1", "Table")]
    public void QualifiedNamesAreNotSplitOnQuotedDots(SqlDialect dialect, string text, string ns, string relation)
    {
        Assert.True(SqlLanguage.TryParseQualifiedName(text, dialect, out var schema, out var name));
        Assert.Equal((ns, relation), (schema, name));
        foreach (var tail in new[] { ".other", ";", " -- comment", " foo", "()" })
            Assert.False(SqlLanguage.TryParseQualifiedName(text + tail, dialect, out _, out _));
    }

    [Fact]
    public void Catalog_lookup_respects_completeness_ambiguity_and_dialect()
    {
        Assert.Null(Lookup("select * from pr|", Catalog));
        Assert.Null(Lookup("select p.| from products p", Catalog));
        Assert.Null(Lookup("select p.| from products p", new SqlCatalog(SqlDialect.PostgreSql,
            [Products, Products with { Schema = "other" }])));
        var partial = new SqlCatalog(SqlDialect.ClickHouse, [new("Events", [], "Stats") { ColumnsComplete = false }]);
        var target = Assert.IsType<SqlNameLookup>(Lookup("select e.| from Stats.Events e FINAL", partial));
        Assert.Equal(("Stats", "Events"), (target.Schema, target.Table));
    }

    [Theory]
    [InlineData("with recent as (select p.id, p.title as label from products p) select r.| from recent r", "label", "title")]
    [InlineData("with ids(code) as (select id from products) select i.| from ids as i", "code", "id")]
    [InlineData("select x.| from (select p.title as label, p.price from products p) x", "price", "title")]
    [InlineData("select p.id from products p where exists (select p.| from orders p)", "product_id", "title")]
    [InlineData("select p.id from products p union all select p.| from orders p", "product_id", "title")]
    [InlineData("select p.| from products p union all select p.id from orders p", "title", "product_id")]
    [InlineData("with r as (select id from products union select product_id from orders) select r.| from r", "id", "product_id")]
    public async Task DerivedNamesAreConfinedToTheCaretBlock(string sql, string expected, string absent)
    {
        var hits = await Complete(sql);
        Assert.Contains(hits, h => h.Label == expected);
        Assert.DoesNotContain(hits, h => h.Label == absent);
        Assert.DoesNotContain((await Analyze(sql.Replace("|", expected))).Diagnostics, d => d.Code == MissingKey);
    }

    [Fact]
    public async Task DerivedNamesDoNotEscapeTheCatalogOrGuessAmbiguousProjections()
    {
        Assert.Empty(await Complete("with products as (select id, id from orders) select p.| from products p"));
        Assert.Empty(await Complete("select p.| from products p; select o.id from orders o"));
        Assert.Empty(await Complete("select x.| from (select * from products) x"));
        Assert.Empty(await Complete("with x as (select id from products), x as (select price from products) select x.| from x"));
        var prefix = string.Concat(Enumerable.Repeat("select id from products union all ", 128));
        Assert.Empty(await Complete(prefix + "select p.| from products p"));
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
