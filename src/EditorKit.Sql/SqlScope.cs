using System.Collections.Immutable;
using EditorKit.Core;
using SqlParser.Tokens;
using static EditorKit.Sql.SqlLanguage;

namespace EditorKit.Sql;

// A tolerant outer SELECT scope for incomplete documents. The stricter AST pass
// consumes its bindings only when it can confirm the same source shape.
internal sealed class SqlScope(Schema schema, List<Part> words, IReadOnlyDictionary<string, SqlTable>? local = null,
    IReadOnlyDictionary<int, SqlTable>? derived = null) : ICompletionProvider
{
    private readonly Dictionary<string, SqlTable?> aliases = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Schema, string Name)> incompleteTables = new(StringComparer.Ordinal);
    private readonly HashSet<int> declarations = [];
    private readonly HashSet<int> relationStarts = [];
    private readonly List<SqlSource> sources = [];
    private bool incompleteScope;

    public SqlCatalog Catalog => schema.Catalog;
    public IReadOnlyList<Part> Parts => words;
    public bool IsSimple { get; private set; }

    internal void BindForCompletion()
    {
        IsSimple = true;
        ReadSources([]);
    }
    public bool CanValidate => IsSimple && !incompleteScope && aliases.Count > 0;
    public ImmutableArray<SqlSource> Sources => CanValidate ? [.. sources] : [];

    public void Bind(TextSnapshot snapshot, List<SyntaxToken> colors, List<Diagnostic> problems, CancellationToken token,
        bool lexicalOnly)
    {
        IsSimple = !lexicalOnly && words.Count > 0 && words[0].Is("select") && words.Count(w => w.Is("select")) == 1 &&
                   !words.SkipLast(1).Any(p => p.Token is SemiColon);
        if (IsSimple) ReadSources(problems);
        for (int i = 0; i < words.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var part = words[i];
            if (part.Identifier && part.Name is { } name && i >= 2 && words[i - 1].Token is Period &&
                !declarations.Contains(i) && words[i - 2].Name is { } alias &&
                aliases.GetValueOrDefault(alias) is { } table)
            {
                var column = schema.Column(table, name);
                colors.Add(new(part.Span, TokenKind.Property, column is null ? null : Describe(table, column)));
                if (column is null && table.ColumnsComplete && problems.Count < 100)
                {
                    var matches = table.Columns.Where(c => c.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                        .Take(2).ToArray();
                    var fix = matches.Length != 1 ? null : new QuickFix($"Use {matches[0].Name}", snapshot,
                        new TextEdit(snapshot.GetPoint(part.Span.Start), snapshot.GetPoint(part.Span.End),
                            schema.Spelling(matches[0].Name)));
                    problems.Add(new(part.Span, $"Unknown column on {table.QualifiedName}.", DiagnosticSeverity.Warning)
                        { Code = "sql.column", Fix = fix });
                }
                continue;
            }

            TokenKind? kind = part.Token switch
            {
                Word when declarations.Contains(i) => TokenKind.Type,
                Word when i > 0 && words[i - 1].Token is Colon => TokenKind.Parameter,
                Word when !part.Identifier => TokenKind.Keyword,
                Word when i + 1 < words.Count && words[i + 1].Token is LeftParen => TokenKind.Function,
                Word => TokenKind.Variable,
                SingleQuotedString or DoubleQuotedString or HexStringLiteral or DollarQuotedString => TokenKind.String,
                Number => TokenKind.Number,
                _ => null
            };
            if (kind.HasValue) colors.Add(new(part.Span, kind.Value));
        }
    }

    private void ReadSources(List<Diagnostic> problems)
    {
        int depth = 0;
        bool inFrom = false;
        for (int i = 0; i < words.Count; i++)
        {
            var part = words[i];
            if (part.Token is LeftParen) depth++;
            if (part.Token is RightParen) depth--;
            if (depth != 0) continue;
            if (part.Is("where") || part.Is("group") || part.Is("order") || part.Is("prewhere")) inFrom = false;
            if (!part.Is("from") && !part.Is("join") && !(inFrom && part.Token is Comma)) continue;
            inFrom = true;
            int next = i + 1;
            relationStarts.Add(i);
            if (next >= words.Count || !words[next].Identifier) { incompleteScope = true; continue; }
            string? ns = null;
            if (next + 1 < words.Count && words[next + 1].Token is Period)
            {
                declarations.Add(next);
                ns = words[next].Name;
                next += 2;
                if (next >= words.Count || !words[next].Identifier) { incompleteScope = true; continue; }
            }
            if (next + 1 < words.Count && words[next + 1].Token is LeftParen or Period)
            {
                incompleteScope = true;
                continue;
            }
            declarations.Add(next);
            var name = words[next].Name!;
            var range = words[next].Span;
            bool ambiguous = false;
            var projection = derived?.GetValueOrDefault(range.Start) ??
                             (ns is null ? local?.GetValueOrDefault(name) : null);
            var table = projection ?? schema.Table(ns, name, out ambiguous);
            if (table is null)
            {
                incompleteScope = true;
                if (!ambiguous && Catalog.IsComplete && problems.Count < 100)
                    problems.Add(new(words[next].Span, "Table not found in the active schema.") { Code = "sql.table" });
            }
            next++;
            if (next < words.Count && words[next].Is("as")) next++;
            string alias = next < words.Count && words[next].Identifier ? words[next].Name! : name;
            if (!aliases.TryAdd(alias, table))
            {
                aliases[alias] = null;
                incompleteTables.Remove(alias);
                incompleteScope = true;
            }
            else
            {
                if (table is not null) sources.Add(new(table, alias, range));
                if (projection is null && !ambiguous && table?.ColumnsComplete != true &&
                    (table is not null || !Catalog.IsComplete))
                    incompleteTables[alias] = (ns ?? Catalog.DefaultSchema, name);
            }
        }
    }

    public SqlFilter? Resolve(string? alias, Part field, string clause, bool equality, bool comparedToValue)
    {
        if (!CanValidate || field.Name is not { } name) return null;
        if (alias is not null)
        {
            var table = aliases.GetValueOrDefault(alias);
            if (table is null || schema.Column(table, name) is not { } column) return null;
            return new(table, alias, column, field.Span, clause, equality, comparedToValue);
        }
        SqlFilter? result = null;
        foreach (var (key, candidate) in aliases)
        {
            if (candidate is not { ColumnsComplete: true }) return null;
            if (schema.Column(candidate, name) is not { } column) continue;
            if (result is not null) return null;
            result = new(candidate, key, column, field.Span, clause, equality, comparedToValue);
        }
        return result;
    }

    private enum SiteKind { Table, Column, Parameter }
    private readonly record struct Site(SiteKind Kind, TextSpan Range, string Prefix,
        string? Qualifier = null, int? SchemaStart = null);

    private Site? Locate(CompletionRequest request)
    {
        var at = request.Offset;
        if ((uint)at > request.Snapshot.Length) return null;
        int i = words.FindLastIndex(w => w.Span.Start < at);
        string prefix = "";
        var range = new TextSpan(at, 0);
        if (i >= 0 && words[i].Span.End >= at && words[i].Name is not null)
        {
            range = words[i--].Span;
            prefix = request.Snapshot.GetText(request.Snapshot.GetPoint(range.Start), request.Snapshot.GetPoint(at))
                .TrimStart('"', '\u0060');
        }
        if (i < 0) return null;
        var previous = words[i];
        if (previous.Token is Period && previous.Span.End == range.Start && i >= 1 &&
            words[i - 1].Name is { } qualifier)
        {
            if (relationStarts.Contains(i - 2))
            {
                // Do not offer a qualified replacement across comments or whitespace.
                if (words[i - 1].Span.End != previous.Span.Start) return null;
                return new(SiteKind.Table, range, prefix, qualifier, words[i - 1].Span.Start);
            }
            if (i >= 2 && words[i - 2].Token is Period or Colon) return null;
            return new(SiteKind.Column, range, prefix, qualifier);
        }
        if (previous.Token is Colon && previous.Span.End == range.Start)
            return new(SiteKind.Parameter, range, prefix);
        if (previous.Span.End <= range.Start && request.Snapshot.GetText(
                request.Snapshot.GetPoint(previous.Span.End), request.Snapshot.GetPoint(range.Start)).AsSpan().IsWhiteSpace())
        {
            if (relationStarts.Contains(i)) return new(SiteKind.Table, range, prefix);
            if (aliases.Count == 1 && relationStarts.Count == 1 &&
                (previous.Is("select") || previous.Is("where") || previous.Is("and") || previous.Is("prewhere")))
                return new(SiteKind.Column, range, prefix, aliases.Keys.First());
        }
        return null;
    }

    public SqlNameLookup? GetLookup(CompletionRequest request, CancellationToken token)
    {
        if (!IsSimple) return SqlQueryBlocks.At(schema, words, request.Offset, token)?.GetLookup(request, token);
        if (Locate(request) is not { } site) return null;
        if (site.Kind == SiteKind.Column && incompleteTables.TryGetValue(site.Qualifier!, out var table))
            return new(site.Prefix, table.Schema, table.Name, site.Range);
        if (site.Kind != SiteKind.Table || Catalog.IsComplete) return null;
        var span = site.Range;
        if (site.SchemaStart is int start) span = new(start, span.End - start);
        return new(site.Prefix, site.Qualifier, null, span);
    }

    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
    {
        if (!IsSimple)
        {
            var block = SqlQueryBlocks.At(schema, words, request.Offset, token);
            return block?.CompleteAsync(request, token) ?? new(ImmutableArray<CompletionItem>.Empty);
        }
        if (Locate(request) is not { } site) return new(ImmutableArray<CompletionItem>.Empty);
        var range = site.Range;
        string prefix = site.Prefix;
        var items = ImmutableArray.CreateBuilder<CompletionItem>();
        if (site.Kind == SiteKind.Table) Tables(site.Qualifier);
        else if (site.Kind == SiteKind.Parameter)
        {
            foreach (var parameter in schema.Parameters.Roots)
                Add(parameter.Name, parameter.Name, "parameter", parameter.Description ?? parameter.DataType);
        }
        else if (aliases.GetValueOrDefault(site.Qualifier!) is { } table) Columns(table);
        return new(items.ToImmutable());

        void Add(string name, string insert, string detail, string? description)
        {
            token.ThrowIfCancellationRequested();
            if (items.Count < 100 && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                items.Add(new(name, range, insert, detail, description));
        }

        void Columns(SqlTable table)
        {
            foreach (var column in table.Columns)
            {
                Add(column.Name, schema.Spelling(column.Name), column.DataType ?? "column", Describe(table, column));
                if (items.Count >= 100) break;
            }
        }

        void Tables(string? ns)
        {
            if (ns is null && local is not null)
                foreach (var name in local.Keys) Add(name, schema.Spelling(name), "CTE", null);
            foreach (var table in Catalog.Tables)
            {
                if (ns is null && table.Schema is null && local?.ContainsKey(table.Name) == true) continue;
                if (ns is not null && ns != table.Schema) continue;
                string path = ns is null && table.Schema is { } owner ? schema.Spelling(owner) + "." : "";
                Add(table.Name, path + schema.Spelling(table.Name), "table", table.QualifiedName);
                if (items.Count >= 100) break;
            }
        }
    }

    private static string Describe(SqlTable table, SqlColumn column) =>
        $"{table.QualifiedName}.{column.Name}" + (column.DataType is null ? "" : $" : {column.DataType}") +
        (column.Description is null ? "" : $"\n{column.Description}");
}
