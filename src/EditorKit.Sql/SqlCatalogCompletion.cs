using System.Collections.Immutable;
using EditorKit.Core;

namespace EditorKit.Sql;

/// <summary>A bounded metadata read. A null Relation requests tables by prefix (possibly schema-qualified).
/// Otherwise Relation is a quoted SQL identifier and Prefix is a column prefix. Neither is a statement.</summary>
public sealed record SqlNameRequest(string Prefix, string? Relation);

/// <summary>Display name, dialect-escaped identifier and type or category. A table must be qualified.</summary>
public sealed record SqlNameSuggestion(string Label, string InsertText, string Detail);

/// <summary>Host-owned read of metadata, requested only by explicit completion. Honor cancellation;
/// return an empty array if metadata is unavailable. Never run the document.</summary>
public delegate ValueTask<ImmutableArray<SqlNameSuggestion>> SqlNameProvider(
    SqlNameRequest request, CancellationToken cancellationToken);

internal sealed class SqlCatalogCompletion(ISqlCompletionProvider sql, SqlCatalog catalog, SqlNameProvider fetch)
    : ICompletionProvider
{
    public bool IsTrigger(char typed) => false;

    public async ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
    {
        if (!request.IsExplicit || sql.GetLookup(request, token) is not { } lookup) return [];
        string? relation = lookup.Table == null ? null :
            (lookup.Schema == null ? "" : Quote(lookup.Schema) + ".") + Quote(lookup.Table);
        var prefix = relation == null && lookup.Schema != null ? lookup.Schema + "." + lookup.Prefix : lookup.Prefix;
        if (prefix.Any(char.IsControl) || relation?.Any(char.IsControl) == true) return [];
        var items = await fetch(new(prefix, relation), token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (items.IsDefaultOrEmpty) return [];
        var result = ImmutableArray.CreateBuilder<CompletionItem>();
        foreach (var (label, insert, detail) in items)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(label) || string.IsNullOrEmpty(insert) ||
                label.Length > 2048 || insert.Length > 4096 || label.Any(char.IsControl) || insert.Any(char.IsControl)) continue;
            if (lookup.Table == null)
            {
                if (!SqlLanguage.TryParseQualifiedName(insert, catalog.Dialect, out var schema, out var table) ||
                    label != schema + "." + table || lookup.Schema != null && lookup.Schema != schema ||
                    !table.StartsWith(lookup.Prefix, StringComparison.OrdinalIgnoreCase) &&
                    !label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                    catalog.Tables.Any(t => t.Name == table && t.Schema == schema)) continue;
            }
            else if (!label.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                     insert != Quote(label) && (insert != label || !SqlLanguage.PlainName(label)) ||
                     catalog.Tables.Any(t => t.Name == lookup.Table && t.Schema == lookup.Schema &&
                         t.Columns.Any(c => c.Name == label))) continue;
            result.Add(new(label, lookup.Replacement, insert, detail));
            if (result.Count == 100) break;
        }
        return result.ToImmutable();
    }

    private string Quote(string name) => catalog.Dialect == SqlDialect.ClickHouse
        ? "\u0060" + name.Replace("\\", "\\\\").Replace("\u0060", "\\\u0060") + "\u0060"
        : "\"" + name.Replace("\"", "\"\"") + "\"";
}
