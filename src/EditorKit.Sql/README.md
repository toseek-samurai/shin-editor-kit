# Shin EditorKit: SQL

Give a query editor PostgreSQL or ClickHouse completion using the catalog your app supplies. Inspect SQL without connecting to a database.

## Get started

Reference `Shin.EditorKit.Sql` in a .NET 10 project. Use matching versions of all Shin EditorKit packages.

```csharp
using EditorKit.Core;
using EditorKit.Sql;

var products = new SqlTable("products", [new("id", "bigint"), new("title", "text")]);
var catalog = new SqlCatalog(SqlDialect.PostgreSql, [products]);
var sql = SqlLanguage.Create(catalog, new ExplicitColumnsValidator());
var query = new EditorDocument("SELECT * FROM products");
var analysis = await sql.Analyzer!.AnalyzeAsync(query.Snapshot, CancellationToken.None);
foreach (var issue in analysis.Diagnostics)
    Console.WriteLine(issue.Code);
```

Use `sql` in a desktop view, or supply it to a tagged template with the JavaScript package. Pass only authorized metadata. Index hints are advisory. The optional PostgreSQL plan viewer uses an estimated JSON plan supplied by your application.

RC.12 adds keyword case actions. Ask `sql.CodeActions` for a selection or caret, preview the proposed edits and apply only the user's choice. Strings and comments keep their original case.

![A PostgreSQL query with catalog and validator hints](https://raw.githubusercontent.com/toseek-samurai/shin-editor-kit/main/docs/postgres-catalog.png)

[Catalogs, custom validators and plans](https://github.com/toseek-samurai/shin-editor-kit/blob/main/docs/stage-5.md#supply-sql-metadata) · [Documentation](https://github.com/toseek-samurai/shin-editor-kit/tree/main/docs) · [Report an issue](https://github.com/toseek-samurai/shin-editor-kit/issues)
