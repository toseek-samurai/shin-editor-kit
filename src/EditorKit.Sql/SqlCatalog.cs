using System.Collections.Immutable;
using EditorKit.Core;

namespace EditorKit.Sql;

/// <summary>The host chooses a profile. Dialects are never guessed from a query.</summary>
public enum SqlDialect
{
    /// <summary>PostgreSQL identifiers, parameters and B-tree prefix advice.</summary>
    PostgreSql,
    /// <summary>ClickHouse identifiers and clauses, without PostgreSQL index assumptions.</summary>
    ClickHouse
}

/// <summary>A physical name as stored in the catalog, not a quoted SQL fragment.</summary>
public sealed record SqlColumn(string Name, string? DataType = null, string? Description = null)
{
    /// <summary>Create display hints from structural facts. Null means unknown nullability.</summary>
    public static SqlColumn FromMetadata(string name, string? type, bool primaryKey, bool indexed, bool? nullable)
    {
        string? key = primaryKey ? "Primary key" : indexed ? "Indexed" : null;
        string? constraint = nullable switch { true => "Nullable", false => "NOT NULL", _ => null };
        return new(name, type, key == null || constraint == null ? key ?? constraint : $"{key} / {constraint}");
    }
}

/// <summary>Ordered key columns, excluding INCLUDE columns. Mark partial, expression or unsupported
/// access paths as not simple. A usable non-simple index makes coverage uncertain.</summary>
public sealed record SqlIndex(string Name, ImmutableArray<string> Keys, bool IsUsable = true,
    bool IsSimpleBTree = true, bool IsUnique = false)
{
    /// <summary>Build an advisory catalog only from complete, simple B-tree metadata.
    /// Unknown, partial and expression indexes prevent absence claims for the table.</summary>
    public static ImmutableArray<SqlIndex>? FromMetadata(IEnumerable<SqlIndexMetadata> indexes, bool complete)
    {
        if (!complete) return null;
        var result = ImmutableArray.CreateBuilder<SqlIndex>();
        foreach (var index in indexes)
        {
            if (!index.Valid || !string.Equals(index.Method, "btree", StringComparison.OrdinalIgnoreCase) ||
                index.Partial != false || index.Expression != false ||
                index.Keys.IsDefaultOrEmpty || index.Keys.Any(string.IsNullOrEmpty)) return null;
            result.Add(new(index.Name, index.Keys, IsUnique: index.Unique));
        }
        return result.ToImmutable();
    }
}

/// <summary>Observed index facts. Keys are ordered; unknown partial/expression flags stay null.</summary>
public sealed record SqlIndexMetadata(string Name, ImmutableArray<string> Keys, string Method,
    bool Valid, bool? Partial, bool? Expression, bool Unique = false);

/// <summary>A relation visible to this editing context. Schema denotes a ClickHouse database when applicable.</summary>
public sealed record SqlTable(string Name, ImmutableArray<SqlColumn> Columns, string? Schema = null)
{
    /// <summary>Null means unknown. An explicitly empty list means verified absence of indexes.</summary>
    public ImmutableArray<SqlIndex>? Indexes { get; init; }
    /// <summary>Set false for partial or permission-filtered column metadata.</summary>
    public bool ColumnsComplete { get; init; } = true;
    /// <summary>Set false for views, foreign tables and other nonphysical sources.</summary>
    public bool IsPhysical { get; init; } = true;
    /// <summary>Display name only, not SQL to execute.</summary>
    public string QualifiedName => Schema is null ? Name : $"{Schema}.{Name}";
}

/// <summary>A named placeholder without a value. Supply only names the editor may disclose.</summary>
public sealed record SqlParameter(string Name, string? DataType = null)
{
    /// <summary>Display-only help for a named or dotted binding. Never supply actual values.</summary>
    public string? Description { get; init; }
}

/// <summary>Unquoted names for a host catalog lookup. A null Table requests tables;
/// otherwise request columns of that table. For tables Replacement includes the
/// optional schema prefix: insert the complete qualified name. Never execute as SQL.</summary>
public sealed record SqlNameLookup(string Prefix, string? Schema, string? Table, TextSpan Replacement);

/// <summary>The completion provider returned by SqlLanguage.Create. Lookup planning uses
/// the same cached dialect tokens and scopes as local completion and performs no I/O.</summary>
public interface ISqlCompletionProvider : ICompletionProvider
{
    /// <summary>Return a missing catalog lookup, or null for local or ambiguous sites.
    /// The host decides whether, when and under which permissions to fetch names.</summary>
    SqlNameLookup? GetLookup(CompletionRequest request, CancellationToken cancellationToken);
}

/// <summary>Immutable metadata for one connection, principal and revision. Replace the language to change contexts.</summary>
public sealed record SqlCatalog(SqlDialect Dialect, ImmutableArray<SqlTable> Tables)
{
    /// <summary>Only a complete catalog can establish a missing table.</summary>
    public bool IsComplete { get; init; }
    /// <summary>Namespace used to resolve unqualified names. Without one the table must be unique.</summary>
    public string? DefaultSchema { get; init; }
    /// <summary>Allowed named placeholders, without the leading colon.</summary>
    public ImmutableArray<SqlParameter> Parameters { get; init; } = [];
    /// <summary>Enable the optional PostgreSQL prefix heuristic for known physical tables.</summary>
    public bool AdviseIndexes { get; init; } = true;
}

/// <summary>A direct, unambiguously bound comparison. Range is the column name in the original source.</summary>
public sealed record SqlFilter(SqlTable Table, string Alias, SqlColumn Column, TextSpan Range,
    string Clause, bool Equality, bool ComparedToValue);

/// <summary>A resolved FROM or JOIN source. The range covers its table name, not the alias.</summary>
public sealed record SqlSource(SqlTable Table, string Alias, TextSpan Range);

/// <summary>Only confirmed references are included. An empty filter set is not proof of an unfiltered query.</summary>
public sealed record SqlValidationContext(TextSnapshot Snapshot, SqlCatalog Catalog, ImmutableArray<SqlFilter> Filters)
{
    /// <summary>Bound relations for an unambiguous, flat query scope.</summary>
    public ImmutableArray<SqlSource> Sources { get; init; } = [];
    /// <summary>Source spans of stars projecting all columns. Excludes aggregations and multiplication.</summary>
    public ImmutableArray<TextSpan> Wildcards { get; init; } = [];
}

/// <summary>A trusted, local rule. Validators may be called concurrently. Observe cancellation and bound work.</summary>
public interface ISqlValidator
{
    /// <summary>Return source-relative diagnostics, never execute SQL or contact a database.</summary>
    IEnumerable<Diagnostic> Validate(SqlValidationContext context, CancellationToken cancellationToken);
}

/// <summary>Optional rule for hosts that want predictable projection size and column names.</summary>
public sealed class ExplicitColumnsValidator : ISqlValidator
{
    /// <inheritdoc/>
    public IEnumerable<Diagnostic> Validate(SqlValidationContext context, CancellationToken cancellationToken)
    {
        foreach (var star in context.Wildcards)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return new(star, "List the required columns explicitly.", DiagnosticSeverity.Information)
                { Code = "sql.wildcard" };
        }
    }
}
