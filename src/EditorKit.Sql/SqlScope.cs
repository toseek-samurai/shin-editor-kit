using System.Collections.Immutable;
using EditorKit.Core;
using SqlParser.Tokens;
using static EditorKit.Sql.SqlLanguage;

namespace EditorKit.Sql;

// A tolerant outer SELECT scope for incomplete documents. The stricter AST pass
// consumes its bindings only when it can confirm the same source shape.
internal sealed class SqlScope(Schema schema, List<Part> words) : ICompletionProvider
{
    private readonly Dictionary<string, SqlTable?> aliases = new(StringComparer.Ordinal);
    private readonly HashSet<int> declarations = [];
    private readonly HashSet<int> relationStarts = [];
    private readonly List<SqlSource> sources = [];
    private bool incompleteScope;

    public SqlCatalog Catalog => schema.Catalog;
    public IReadOnlyList<Part> Parts => words;
    public bool IsSimple { get; private set; }
    public bool CanValidate => IsSimple && !incompleteScope && aliases.Count > 0;
    public ImmutableArray<SqlSource> Sources => CanValidate ? [.. sources] : [];

    public void Bind(TextSnapshot snapshot, List<SyntaxToken> colors, List<Diagnostic> problems, CancellationToken token)
    {
        IsSimple = words.Count > 0 && words[0].Is("select") && words.Count(w => w.Is("select")) == 1 &&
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
                SingleQuotedString or DoubleQuotedString => TokenKind.String,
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
            var table = schema.Table(ns, name, out bool ambiguous);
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
                incompleteScope = true;
            }
            else if (table is not null) sources.Add(new(table, alias, range));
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

    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
    {
        var at = request.Offset;
        if (!IsSimple || at < 0 || at > request.Snapshot.Length) return new(ImmutableArray<CompletionItem>.Empty);
        int i = words.FindLastIndex(w => w.Span.Start < at);
        string prefix = "";
        var range = new TextSpan(at, 0);
        if (i >= 0 && words[i].Span.End >= at && words[i].Name is not null)
        {
            range = words[i--].Span;
            prefix = request.Snapshot.GetText(request.Snapshot.GetPoint(range.Start), request.Snapshot.GetPoint(at))
                .TrimStart('"', '\u0060');
        }
        var items = ImmutableArray.CreateBuilder<CompletionItem>();
        if (i < 0) return new(items.ToImmutable());
        var previous = words[i];
        if (previous.Token is Period && previous.Span.End == range.Start && i >= 1 &&
            words[i - 1].Name is { } qualifier)
        {
            if (relationStarts.Contains(i - 2)) Tables(qualifier);
            else if (aliases.GetValueOrDefault(qualifier) is { } table) Columns(table);
        }
        else if (previous.Token is Colon && previous.Span.End == range.Start)
        {
            foreach (var parameter in Catalog.Parameters)
                Add(parameter.Name, parameter.Name, "parameter", parameter.DataType);
        }
        else if (previous.Span.End <= range.Start && request.Snapshot.GetText(
                     request.Snapshot.GetPoint(previous.Span.End), request.Snapshot.GetPoint(range.Start)).AsSpan().IsWhiteSpace())
        {
            if (relationStarts.Contains(i)) Tables(null);
            else if (CanValidate && aliases.Count == 1 &&
                     (previous.Is("select") || previous.Is("where") || previous.Is("and") || previous.Is("prewhere")))
                Columns(aliases.Values.First()!);
        }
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
            foreach (var table in Catalog.Tables)
            {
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
