# Local language services

[Install from NuGet](package.md#package-map). Reference only the adapters the application uses.
Neither Shin.EditorKit.Core nor Shin.EditorKit.Avalonia depends on a compiler or a SQL parser.

```xml
<PackageReference Include="Shin.EditorKit.CSharp" Version="[1.0.0-rc.12]" />
<PackageReference Include="Shin.EditorKit.Sql" Version="[1.0.0-rc.12]" />
```

## C# with Roslyn

In **Inventory.cs**, put the caret on the call to `Quote`. F12 selects its declaration. Shift+F12
cycles through references by symbol identity in the same document. Try Ctrl+Shift+Space inside
the argument list or type a comma. The highlighted parameter follows named arguments. For a
member list type a dot after `item` or press Ctrl+Space. Hover and F1 show semantic information.

![C# signature and active argument](csharp-signature.png)

```csharp
using EditorKit.Core;
using EditorKit.CSharp;

var language = CSharpLanguage.Create();
var doc = new EditorDocument("class Sample { int Twice(int n) => n + n; }");
var source = doc.Snapshot;
var analysis = await language.Analyzer!.AnalyzeAsync(source, CancellationToken.None);
int at = source.GetText().IndexOf("n +", StringComparison.Ordinal);
var uses = await language.Navigation!.GetTargetsAsync(source, at, CancellationToken.None);
if (!analysis.Diagnostics.IsEmpty || uses?.Definition is null || uses.References.Length != 2)
    throw new InvalidOperationException();
```

Assign `editor.Language = language` on the UI thread. The default references come from the installed
runtime (core, System.Runtime, Console and LINQ), resolved only on first use. For a real project pass
`CSharpLanguage.Create(compilation, originalTree)`. The adapter replaces that tree in an immutable
compilation for each revision. Omit the tree to add a new file. Reassign a new language instance when
references, options or another file changes. For single-file hosts without assembly locations supply
a compilation with explicit metadata references. The host owns project loading.

The adapter uses [Microsoft.CodeAnalysis.CSharp 5.0.0](https://www.nuget.org/packages/Microsoft.CodeAnalysis.CSharp/5.0.0)
and its [semantic model](https://learn.microsoft.com/en-us/dotnet/csharp/roslyn-sdk/get-started/semantic-analysis).
It never emits or executes the buffer. It does not run MSBuild, code generators or third-party analyzers.
By default results are for the active file, not project-wide find-usages. Completion looks up visible symbols or
receiver members, limits names and groups overloads by name; it is not the IDE's full completion engine.
Call help targets a resolved method or a single candidate. A declaration outside the buffer has no local
jump target. Inputs above 262,144 UTF-16 units get a limit notice; at most 200 diagnostics are displayed.

To expose other open buffers for definitions and references, use the same immutable compilation:

```csharp
var language = CSharpLanguage.CreateProject(compilation, currentTree,
    new CSharpBuffer(otherTree, new Uri("editor://workspace/other.cs"), otherBuffer.Snapshot));
```

The host maps a navigation event back to an approved buffer, verifies its snapshot and selects
the returned span. Up to 31 peers are allowed. Each tree must belong to this compilation and
match its snapshot exactly. Recreate the language when peers change. URIs do not open files.
This is not an MSBuild workspace or a solution-wide index. [Formatting](stage-7.md) uses
Roslyn normalization and checks syntax equivalence; invalid input and directives are declined.

## SQL keyword actions

Starting with RC.12, use `language.CodeActions!.GetActionsAsync(snapshot, range, token)`
on a SQL language or its containing JavaScript template. Use a zero-length
range for the caret or a selection containing whole keywords. Show the returned
proposals for review and call `fix.TryApply(document)` only on acceptance.
Quoted strings, comments and host expressions are not case-converted.
An action is bounded to 128 edits. A stale proposal does not modify the document.

## Supply SQL metadata

Open **products.pg.sql**. The price filter can use the known `tenant_id, price` key prefix. The
category filter has no corresponding leading key. The blue price note comes from a host validator,
not from the indexing rule. Type `p.` to see the host's column names, types and descriptions.
**events.ch.sql** uses a different catalog; try `e.` and inspect `FINAL` and `PREWHERE`.

![PostgreSQL metadata, host policy and index advice](postgres-catalog.png)

The following is a complete nonvisual example. It needs only Shin.EditorKit.Sql and the transitive Core.
Use the same language instance in a control or inject it with `JavaScriptLanguage.Create("sql", sql)`.

```csharp
using EditorKit.Core;
using EditorKit.Sql;

var products = new SqlTable("products",
[
    new("id", "bigint"), new("tenant_id", "integer"),
    new("price", "numeric", "Published unit price"), new("category", "text")
], "store")
{
    Indexes = [
        new("pk", ["id"], IsUnique: true),
        new("by_tenant_price", ["tenant_id", "price"])
    ]
};
var catalog = new SqlCatalog(SqlDialect.PostgreSql, [products])
{
    DefaultSchema = "store",
    Parameters = [new("tenantId", "integer"), new("minimum", "numeric")]
};
var sql = SqlLanguage.Create(catalog, new ExplicitColumnsValidator(), new PricePolicy());
var source = new EditorDocument("SELECT * FROM products p WHERE p.price > :minimum").Snapshot;
var result = await sql.Analyzer!.AnalyzeAsync(source, CancellationToken.None);
var codes = result.Diagnostics.Select(d => d.Code).ToArray();
if (!codes.SequenceEqual(["sql.wildcard", "NO_INDEX_FOR_FILTER", "shop.price"]))
    throw new InvalidOperationException();

sealed class PricePolicy : ISqlValidator
{
    public IEnumerable<Diagnostic> Validate(SqlValidationContext context, CancellationToken token)
    {
        foreach (var filter in context.Filters)
        {
            token.ThrowIfCancellationRequested();
            if (filter is { Table.QualifiedName: "store.products", Column.Name: "price", Clause: "WHERE" })
                yield return new(filter.Range, "Check the currency of this amount.", DiagnosticSeverity.Information)
                    { Code = "shop.price" };
        }
    }
}
```

1. Build the immutable catalog outside the UI thread. Supply only authorized names, types, descriptions
   and key metadata. Never supply row data, bind values or credentials. Names are physical names, not SQL
   fragments. Use a separate catalog for each effective connection, identity and schema revision.
2. On a context switch disconnect the old language immediately. Verify the request still belongs to
   the selected context after loading. Then assign `editor.Language = SqlLanguage.Create(newCatalog, ...)`
   on the UI thread. Recreate outer JavaScript or Markdown adapters when their embedded catalog changes.
   No mutable global registry or database connection is involved.
3. Set `IsComplete` **only** for a complete table inventory. For a partial column listing, set
   `ColumnsComplete = false`. Missing metadata is not a missing database object. To work without a
   catalog use `new SqlCatalog(SqlDialect.ClickHouse, [])`. The dictionary overload remains available
   for simple PostgreSQL column lists with no index knowledge.
4. `Indexes = null` means unknown and disables index advice. `Indexes = []` means a verified empty list.
   List **key columns in order**, not INCLUDE columns. Mark invalid, unready or non-live indexes
   `IsUsable: false`. Mark partial, expression and other unsupported indexes `IsSimpleBTree: false`.
   A usable non-simple index suppresses the heuristic for that table rather than guessing its applicability.
   Mark views and foreign tables `IsPhysical = false`. Turn off the heuristic entirely with `AdviseIndexes = false`.

### Validation boundary

- Starting with RC.6, PostgreSQL JSON text extraction keeps the entire operand
  in both `doc->>'key'` and `doc->>0`. RC.5 could report a false `sql.literal`
  and hide later completions. No change to stored SQL is needed.
- The lexer, unfinished-token retry and advisory AST share the same private
  input, preserving UTF-16 offsets and line breaks. SqlParserCS 0.6.5 advances
  twice at the [long arrow](https://github.com/TylerBrinks/SqlParser-cs/blob/d95fb53f6bbee0a0aa6d8143a8cdd3e51d690fac/src/SqlParser/Tokenizer.cs#L655).
  Use the syntax of `-> ` for those three positions; the adapter never infers
  the type or value of the result. Keep the bounded reader for escaped literals:
  the upstream decoder can continue reading at EOF. Do not feed the original
  draft directly to a second parser. Validators receive the original snapshot.
- For simple statements a tolerant token pass supports an outer SELECT, FROM/JOIN aliases, qualified columns, relation
  names and named parameters. Identifiers fold to lowercase when unquoted in PostgreSQL. ClickHouse
  uses case-sensitive catalog names. Completion never guesses between duplicate aliases or schemas.
  Ambiguous bare column filters are skipped. Only a uniquely matching column prefix offers a correction.
- When a string, quoted identifier or comment is unfinished, the dialect lexer gets
  one attempt to recover the prefix. The original `sql.literal` remains; no text is
  inserted. Only lexical colors and host parameter paths in verified code are available.
  Schema diagnostics, database lookups, quick fixes and AST rules resume after the
  token is closed. If the prefix cannot be verified, only the diagnostic is returned.
- [SqlParserCS 0.6.5](https://github.com/TylerBrinks/SqlParser-cs) provides dialect tokenization and an AST
  check for local rules. Failed or unsupported parsing suspends the rules; lack of diagnostics does **not**
  certify valid SQL. No general CTE, nested SELECT, union or procedural scope resolution. The adapter
  recognizes direct equality and range comparisons under conjunctions, not arbitrary expressions,
  OR branches or functions wrapping columns. A missing filter in this model is not proof of its absence.
- [Query block completion](../src/EditorKit.Sql/SqlQueryBlocks.cs) also tracks named CTE outputs, aliased derived tables and separate UNION/EXCEPT/INTERSECT branches. It is bounded (128 blocks, depth 24). Explicit columns and aliases are useful here; do not rely on star expansion, correlated scopes, recursive CTE semantics or procedural SQL. Complex scopes do not inherit physical-table index hints.
- PostgreSQL `NO_INDEX_FOR_FILTER` is advisory. It checks the leading column or equality-constrained
  preceding keys of the same alias in WHERE and JOIN ON. A complete unique key compared to values in
  WHERE suppresses additional index hints for that alias. This is not planner equivalence:
  [PostgreSQL can use other access paths, including skip scans](https://www.postgresql.org/docs/current/indexes-multicolumn.html).
  No index DDL or automatic database changes. Validate performance separately using the target planner.
- ClickHouse does not inherit PostgreSQL warnings. Its [sparse primary index](https://clickhouse.com/docs/primary-indexes)
  requires different evidence. PREWHERE predicates are available to host validators for supported shapes.
- Rules are trusted in-process code. They run on analysis workers, not in the completion path. Use bounded,
  cancellable work. Return UTF-16 spans in the provided snapshot. Never retain a live control. A fix must
  belong to that snapshot; projections recheck all edits. The optional `ExplicitColumnsValidator` flags
  a projected star, not COUNT(*) or multiplication. See [both sample catalogs](../samples/EditorKit.Playground/StoreCatalog.cs).
- Budget: 65,536 UTF-16 units, 8,192 non-whitespace tokens, 64 levels of parentheses and up to 100 results
  per completion or analysis. SQL is not executed. JavaScript holes retain their synthetic placeholders;
  no interpolated value reaches the parser.

## PostgreSQL query plans

Select **products.pg.sql** and click **Plan**. The [host sample](../samples/EditorKit.Playground/StoreCatalog.cs)
supplies a synthetic estimate for that original text. Editing clears the panel and its advisory.
Undo restores the text; explicitly open Plan again to attach the example to the new revision.

![Estimated plan with an index scan and a filtered sequential scan](postgres-plan.png)

The host owns the planner, permissions, parameter binding and cancellation. EditorKit never connects to
a database, builds an EXPLAIN statement or sends text on edit. Use an authorized, explicit plan action.
The input is the **JSON array** returned by PostgreSQL [EXPLAIN (FORMAT JSON)](https://www.postgresql.org/docs/current/sql-explain.html),
not console output or a results envelope. Do not use ANALYZE: it executes the statement.
Sanitize results before transfer. Filter expressions and row values can contain private data.

```csharp
using EditorKit.Core;
using EditorKit.Sql;

var document = new EditorDocument("SELECT id FROM store.products p WHERE p.id > 42");
var catalog = new SqlCatalog(SqlDialect.PostgreSql,
    [new SqlTable("products", [new("id", "bigint")], "store")]);
var basis = document.Snapshot;
var estimatedJson = """
    [{"Plan":{"Node Type":"Seq Scan","Relation Name":"products","Schema":"store","Alias":"p",
              "Plan Rows":70,"Total Cost":14.50,"Filter":"(id > 42)"}}]
    """;
var plan = PostgresPlan.Parse(basis, catalog, estimatedJson);
if (!plan.IsCurrent(document.Snapshot, catalog)) return;
var language = SqlLanguage.Create(catalog, plan);
var report = await language.Analyzer!.AnalyzeAsync(basis, CancellationToken.None);
if (report.Diagnostics.Single().Code != "PG_FILTERED_SEQ_SCAN" || plan.Nodes[0].EstimatedRows != 70)
    throw new InvalidOperationException();
```

- Capture both objects **before** requesting a plan. Check `IsCurrent` against the live snapshot
  and active catalog on the UI thread before showing nodes or assigning the language. Reject a
  superseded request even for the same snapshot. Replace the catalog instance when permissions,
  parameter context, planner settings or connection change. A JSON plan cannot prove which text
  produced it. Remove the old plan from both UI and validators on context changes.
- `Nodes` is a preorder list, with depth starting at zero. Costs are cumulative planner units,
  **not milliseconds**. Rows are estimated output per invocation, not rows examined. Costs and rows
  can be absent. The parser retains operation and identifier labels, never the original JSON,
  filter expression or bind values. Treat even the labels as private.
- A filtered sequential scan for one known physical source gets an **information** marker on
  its table name when alias, relation and any supplied schema match. No guessed column attribution,
  automatic index suggestion or DDL. This marker is independent of `NO_INDEX_FOR_FILTER`.
  Ambiguous or unsupported SQL can still have a viewable plan without inline markers.
- The parser accepts one PostgreSQL estimate, up to 1 MiB UTF-8, 512 nodes and 32 levels.
  Bound the host response **before** reading it into memory. Malformed or oversized plans and
  detected execution statistics raise `FormatException`. Handle these separately from editor errors.
  ClickHouse plans have a different structure and are not accepted.

## Extension points and verification

Implement `ISignatureHelpProvider` or `ISymbolNavigationProvider` independently and attach via the
`Signatures` and `Navigation` properties of `EditorLanguage`. A signature's active span is relative to
its **label**. Symbol ranges are relative to the requested **snapshot**. The control cancels work on
movement or replacement, and validates view, revision, selection and provider before display.
`LanguageRevisionCache<T>` shares one weakly keyed parse across services; put optional expensive
work outside its factory. These additional services are for the top-level language in this preview.
For external definitions, reference queries and rename previews see the [optional LSP adapter](lsp.md).

Run the [standard verification](../README.md#verify). See [Roslyn tests](../tests/EditorKit.Tests/CSharpTests.cs),
[SQL tests](../tests/EditorKit.Tests/SqlTests.cs) and [native service smoke](../samples/EditorKit.Playground/MainWindow.ServiceSmoke.cs).
The desktop checks exercise C# navigation and signatures, stale responses, schema completion and validator output.
Windows x64 and Ubuntu x64 via WSLg run binaries cross-built on macOS arm64. See [native WPF and WinForms checks](stage-6.md) for Windows coverage.
