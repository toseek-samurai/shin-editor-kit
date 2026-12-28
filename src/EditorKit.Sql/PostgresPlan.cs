using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.Sql;

/// <summary>A planner estimate, in preorder. Rows are output rows, not scanned rows; cost is not time.</summary>
public sealed record PostgresPlanNode(int Depth, string Operation, string? Schema, string? Relation,
    string? Alias, string? Index, long? EstimatedRows, double? TotalCost, bool HasFilter, bool ParallelAware);

/// <summary>A host-supplied PostgreSQL EXPLAIN (FORMAT JSON) for one revision and catalog.
/// Does not execute SQL, retain expressions or infer that a sequential scan is a mistake.</summary>
public sealed class PostgresPlan : ISqlValidator
{
    private readonly WeakReference<TextSnapshot> revision;
    private readonly SqlCatalog catalog;

    private PostgresPlan(TextSnapshot snapshot, SqlCatalog catalog, ImmutableArray<PostgresPlanNode> nodes)
    {
        revision = new(snapshot);
        this.catalog = catalog;
        Nodes = nodes;
    }

    /// <summary>Root followed by its descendants, with bounded labels and no expressions or literals.</summary>
    public ImmutableArray<PostgresPlanNode> Nodes { get; }

    /// <summary>Test identity, not the revision number or structural equality of schemas.</summary>
    public bool IsCurrent(TextSnapshot snapshot, SqlCatalog context) =>
        ReferenceEquals(catalog, context) && revision.TryGetTarget(out var basis) && basis == snapshot;

    /// <summary>Read one estimated plan (up to 1 MiB UTF-8, 512 nodes and 32 levels).
    /// The host captures the snapshot and context before requesting the plan.</summary>
    /// <exception cref="FormatException">Invalid, oversized, multiple or executed plans.</exception>
    public static PostgresPlan Parse(TextSnapshot snapshot, SqlCatalog catalog, string json,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(json);
        if (catalog.Dialect != SqlDialect.PostgreSql)
            throw new ArgumentException("A PostgreSQL catalog is required.", nameof(catalog));
        cancellationToken.ThrowIfCancellationRequested();
        const int maxBytes = 1 << 20;
        if (json.Length > maxBytes || Encoding.UTF8.GetByteCount(json) > maxBytes) throw Invalid();
        var result = ImmutableArray.CreateBuilder<PostgresPlanNode>();
        try
        {
            using var parsed = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                MaxDepth = 72, AllowDuplicateProperties = false
            });
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 1 ||
                root[0].ValueKind != JsonValueKind.Object || root[0].TryGetProperty("Execution Time", out _) ||
                !root[0].TryGetProperty("Plan", out var plan)) throw Invalid();
            Visit(plan, 0);
            return new(snapshot, catalog, result.ToImmutable());
        }
        catch (JsonException) { throw Invalid(); }

        void Visit(JsonElement item, int depth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth >= 32 || result.Count >= 512 || item.ValueKind != JsonValueKind.Object ||
                item.TryGetProperty("Actual Rows", out _) || item.TryGetProperty("Actual Loops", out _))
                throw Invalid();

            string? Read(string key)
            {
                if (!item.TryGetProperty(key, out var value)) return null;
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 and <= 256 } s ||
                    s.Any(char.IsControl)) throw Invalid();
                return s;
            }

            long? rows = null;
            if (item.TryGetProperty("Plan Rows", out var estimate))
            {
                if (estimate.ValueKind != JsonValueKind.Number || !estimate.TryGetInt64(out long n) || n < 0)
                    throw Invalid();
                rows = n;
            }
            double? cost = null;
            if (item.TryGetProperty("Total Cost", out var total))
            {
                if (total.ValueKind != JsonValueKind.Number || !total.TryGetDouble(out double n) ||
                    !double.IsFinite(n) || n < 0) throw Invalid();
                cost = n;
            }
            bool filtered = item.TryGetProperty("Filter", out var filter);
            if (filtered && filter.ValueKind != JsonValueKind.String) throw Invalid();
            bool parallel = item.TryGetProperty("Parallel Aware", out var flag);
            if (parallel && flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
            result.Add(new(depth, Read("Node Type") ?? throw Invalid(), Read("Schema"), Read("Relation Name"),
                Read("Alias"), Read("Index Name"), rows, cost, filtered, parallel && flag.GetBoolean()));
            if (!item.TryGetProperty("Plans", out var children)) return;
            if (children.ValueKind != JsonValueKind.Array) throw Invalid();
            foreach (var child in children.EnumerateArray()) Visit(child, depth + 1);
        }

        static FormatException Invalid() => new("Expected one bounded PostgreSQL estimated JSON plan.");
    }

    /// <summary>Annotate only unambiguously bound filtered sequential scans. No changes are proposed.</summary>
    public IEnumerable<Diagnostic> Validate(SqlValidationContext context, CancellationToken cancellationToken)
    {
        if (!IsCurrent(context.Snapshot, context.Catalog)) yield break;
        foreach (var source in context.Sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!source.Table.IsPhysical) continue;
            var matches = Nodes.Where(n => n.Relation == source.Table.Name &&
                (n.Schema is null || n.Schema == source.Table.Schema) && n.Alias == source.Alias).Take(2).ToArray();
            if (matches is not [{ Operation: "Seq Scan", HasFilter: true } scan]) continue;
            var rows = scan.EstimatedRows is { } count ? $" Estimated output: {count:N0} rows." : "";
            var kind = scan.ParallelAware ? "Parallel sequential" : "Sequential";
            yield return new(source.Range, $"{kind} scan with filter.{rows}", DiagnosticSeverity.Information)
                { Code = "PG_FILTERED_SEQ_SCAN" };
        }
    }
}
