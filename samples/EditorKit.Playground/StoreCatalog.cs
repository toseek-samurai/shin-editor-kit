using EditorKit.Core;
using EditorKit.Sql;

namespace EditorKit.Playground;

// The host supplies one immutable catalog per connection. No live discovery.
internal static class StoreCatalog
{
    private static readonly SqlCatalog Store = new(SqlDialect.PostgreSql,
        [
            new SqlTable("products",
            [
                new("id", "bigint", "Catalog key"), new("title", "text", "Display name"),
                new("price", "numeric", "Published unit price"), new("category", "text"),
                new("available", "boolean"), new("tenant_id", "integer")
            ], "store")
            {
                Indexes = [new("products_pk", ["id"], IsUnique: true), new("by_tenant_price", ["tenant_id", "price"])]
            },
            new SqlTable("orders",
            [
                new("id", "bigint"), new("product_id", "bigint"), new("quantity", "integer"),
                new("created_at", "timestamptz")
            ], "store")
            {
                Indexes = [new("orders_pk", ["id"], IsUnique: true), new("by_product", ["product_id"])]
            }
        ])
        {
            IsComplete = true,
            DefaultSchema = "store",
            Parameters = [new("tenantId", "integer"), new("category", "text"), new("minimum", "numeric")]
        };

    public static EditorLanguage PostgreSql(params ISqlValidator[] extra) =>
        SqlLanguage.Create(Store, [new PublishedPriceRule(), new ExplicitColumnsValidator(), .. extra]);

    public static PostgresPlan SamplePlan(TextSnapshot original) => PostgresPlan.Parse(original, Store, """
        [{"Plan":{"Node Type":"Limit","Total Cost":604.20,"Plan Rows":50,"Plans":[
          {"Node Type":"Sort","Total Cost":605.60,"Plan Rows":610,"Plans":[
            {"Node Type":"Nested Loop","Plan Rows":610,"Total Cost":573.10,"Plans":[
              {"Node Type":"Seq Scan","Relation Name":"products","Schema":"store","Alias":"p",
               "Plan Rows":152,"Total Cost":243.25,"Filter":"(category = $1)"},
              {"Node Type":"Index Scan","Relation Name":"orders","Schema":"store","Alias":"o",
               "Index Name":"by_product","Plan Rows":4,"Total Cost":2.13}
            ]}
          ]}
        ]}}]
        """);

    public static EditorLanguage ClickHouse() => SqlLanguage.Create(new SqlCatalog(SqlDialect.ClickHouse,
    [
        new SqlTable("events",
        [
            new("eventTime", "DateTime64(3)"), new("productId", "UInt64"),
            new("eventType", "LowCardinality(String)"), new("quantity", "UInt32")
        ], "analytics")
    ])
    {
        DefaultSchema = "analytics",
        Parameters = [new("since", "DateTime64(3)"), new("eventType", "String")]
    }, new ExplicitColumnsValidator());

    private sealed class PublishedPriceRule : ISqlValidator
    {
        public IEnumerable<Diagnostic> Validate(SqlValidationContext context, CancellationToken cancellationToken)
        {
            foreach (var filter in context.Filters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (filter is { Table.Name: "products", Column.Name: "price", Clause: "WHERE" })
                    yield return new(filter.Range, "Excludes products awaiting a price.", DiagnosticSeverity.Information)
                        { Code = "store.unpriced" };
            }
        }
    }
}
