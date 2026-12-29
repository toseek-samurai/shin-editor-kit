using System.Collections.Immutable;
using EditorKit.Core;
using SqlParser;
using SqlParser.Dialects;
using SqlParser.Tokens;

namespace EditorKit.Sql;

/// <summary>Schema-aware SQL services. No database access, query execution or connection strings.</summary>
public static class SqlLanguage
{
    /// <summary>Create a PostgreSQL catalog without index metadata from a simple list of names.</summary>
    public static EditorLanguage Create(IReadOnlyDictionary<string, string[]> tables) =>
        Create(new SqlCatalog(SqlDialect.PostgreSql, [.. tables.Select(t => new SqlTable(t.Key,
            [.. t.Value.Select(c => new SqlColumn(c))]))]));

    /// <summary>Bind a new adapter to immutable host metadata and an optional set of local validators.</summary>
    public static EditorLanguage Create(SqlCatalog catalog, params ISqlValidator[] validators)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(validators);
        foreach (var rule in validators) ArgumentNullException.ThrowIfNull(rule);
        var provider = new Provider(new Schema(catalog), validators.ToArray());
        return new(provider, provider);
    }

    /// <summary>Local completion followed by an optional host lookup on an explicit command.
    /// The callback receives only the requested identifiers. Its results do not change the catalog.</summary>
    public static EditorLanguage CreateWithLookup(SqlCatalog catalog, SqlNameProvider fetch, params ISqlValidator[] validators)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        var language = Create(catalog, validators);
        var provider = (ISqlCompletionProvider)language.Completion!;
        return language with { Completion = new CompletionSources(provider, new SqlCatalogCompletion(provider, catalog, fetch)) };
    }

    internal static bool PlainName(string value) => value.Length != 0 &&
        (char.IsLetter(value[0]) || value[0] == '_') && value.All(c => char.IsLetterOrDigit(c) || c is '_' or '$');

    /// <summary>Decode a single schema-qualified identifier. Does not accept comments,
    /// expressions, trailing tokens or partially quoted names.</summary>
    public static bool TryParseQualifiedName(string text, SqlDialect dialect, out string schema, out string table)
    {
        schema = table = "";
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4096 || text.Any(char.IsControl)) return false;
        var rest = text.AsSpan().Trim();
        if (!TakeName(ref rest, dialect, out var owner) || rest.IsEmpty || rest[0] != '.') return false;
        rest = rest[1..].TrimStart();
        if (!TakeName(ref rest, dialect, out var name) || !rest.IsEmpty) return false;
        schema = owner;
        table = name;
        return true;
    }

    private static bool TakeName(ref ReadOnlySpan<char> text, SqlDialect dialect, out string name)
    {
        name = "";
        if (text.IsEmpty) return false;
        char quote = text[0];
        if (quote != '"' && !(dialect == SqlDialect.ClickHouse && quote == '\u0060'))
        {
            int end = text.IndexOf('.');
            if (end < 0) end = text.Length;
            name = text[..end].TrimEnd().ToString();
            if (!PlainName(name)) return false;
            if (dialect == SqlDialect.PostgreSql) name = name.ToLowerInvariant();
            text = text[end..];
            return true;
        }
        var decoded = new System.Text.StringBuilder();
        for (int i = 1; i < text.Length; i++)
        {
            char ch = text[i];
            if (dialect == SqlDialect.ClickHouse && ch == '\\')
            {
                if (++i == text.Length || text[i] != quote && text[i] != '\\') return false;
                ch = text[i];
            }
            else if (ch == quote)
            {
                if (i + 1 == text.Length || text[i + 1] != quote)
                {
                    name = decoded.ToString();
                    text = text[(i + 1)..].TrimStart();
                    return name.Length > 0;
                }
                i++;
            }
            decoded.Append(ch);
        }
        return false;
    }

    private sealed record Revision(LanguageAnalysis Base, SqlScope? Scope = null, string? Source = null, Dialect? Dialect = null)
    {
        public LanguageAnalysis? Validated;
    }

    private sealed class Provider(Schema schema, ISqlValidator[] rules) : ILanguageAnalyzer, ISqlCompletionProvider
    {
        private readonly LanguageRevisionCache<Revision> cache = new((source, token) => Parse(source, schema, token));

        public bool IsTrigger(char typed) => typed is '.' or ':' or '_' || char.IsLetterOrDigit(typed);

        public SqlNameLookup? GetLookup(CompletionRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return cache.Get(request.Snapshot, cancellationToken).Scope?.GetLookup(request, cancellationToken);
        }

        public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
        {
            var revision = cache.Get(request.Snapshot, token);
            if (schema.Parameters.Members(request, revision.Base) is { } items) return new(items);
            return revision.Scope?.CompleteAsync(request, token)
                ?? new ValueTask<ImmutableArray<CompletionItem>>(ImmutableArray<CompletionItem>.Empty);
        }

        public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken token)
        {
            var revision = cache.Get(snapshot, token);
            if (revision.Scope is not { IsSimple: true } scope) return new(revision.Base);
            lock (revision)
            {
                token.ThrowIfCancellationRequested();
                if (revision.Validated is { } done) return new(done);
                var issues = revision.Base.Diagnostics.ToList();
                SqlPredicates.Analyze(snapshot, revision.Source!, revision.Dialect!, scope, rules, issues, token);
                token.ThrowIfCancellationRequested();
                revision.Validated = issues.Count == revision.Base.Diagnostics.Length ? revision.Base :
                    revision.Base with { Diagnostics = [.. issues.OrderBy(d => d.Span.Start).Take(100)] };
                return new(revision.Validated);
            }
        }
    }

    internal sealed class Schema
    {
        public SqlCatalog Catalog { get; }
        public SqlParameterNames Parameters { get; }
        private readonly Dictionary<(string? Schema, string Name), SqlTable> qualified = [];
        private readonly Dictionary<string, SqlTable?> names = [];
        private readonly Dictionary<SqlTable, Dictionary<string, SqlColumn>> columns = [];

        public Schema(SqlCatalog catalog)
        {
            Catalog = catalog;
            if (!Enum.IsDefined(catalog.Dialect) || catalog.Tables.IsDefault || catalog.Parameters.IsDefault)
                throw new ArgumentException("Expected a dialect and initialized catalog arrays.", nameof(catalog));
            Parameters = new(catalog.Parameters);
            foreach (var table in catalog.Tables)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(table.Name);
                if (table.Columns.IsDefault || table.Indexes is { IsDefault: true } ||
                    table.Indexes is { } keys && keys.Any(k => k.Keys.IsDefaultOrEmpty && k.IsSimpleBTree))
                    throw new ArgumentException("Invalid column or index metadata.", nameof(catalog));
                qualified.Add((table.Schema, table.Name), table);
                if (!names.TryAdd(table.Name, table)) names[table.Name] = null;
                columns.Add(table, table.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal));
            }
        }

        public SqlTable? Table(string? schema, string name, out bool ambiguous)
        {
            ambiguous = false;
            if ((schema ?? Catalog.DefaultSchema) is { } ns) return qualified.GetValueOrDefault((ns, name));
            if (!names.TryGetValue(name, out var value)) return null;
            ambiguous = value is null;
            return value;
        }

        public SqlColumn? Column(SqlTable table, string name) => columns[table].GetValueOrDefault(name);

        public string Spelling(string name)
        {
            if (name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') &&
                name.All(c => char.IsLetterOrDigit(c) || c == '_') && !Part.Keyword(name) &&
                (Catalog.Dialect == SqlDialect.ClickHouse || name == name.ToLowerInvariant())) return name;
            return "\"" + name.Replace("\"", "\"\"") + "\"";
        }
    }

    internal readonly record struct Part(Token Token, TextSpan Span, string? Name)
    {
        public bool Is(string keyword) => Token is Word { QuoteStyle: null } &&
            string.Equals(Name, keyword, StringComparison.OrdinalIgnoreCase);
        public bool Identifier => Name is not null && (Token is Word { QuoteStyle: not null } || !Keyword(Name));
        public static bool Keyword(string word) => word.ToUpperInvariant() is
            "SELECT" or "FROM" or "AS" or "JOIN" or "INNER" or "LEFT" or "RIGHT" or "FULL" or "OUTER" or "ON" or
            "WHERE" or "AND" or "OR" or "NOT" or "NULL" or "IS" or "ORDER" or "BY" or "GROUP" or "LIMIT" or
            "OFFSET" or "ASC" or "DESC" or "TRUE" or "FALSE" or "DISTINCT" or "HAVING" or "UNION" or "IN" or
            "USING" or "CROSS" or "NATURAL" or "LATERAL" or "WITH" or "FINAL" or "PREWHERE" or "SETTINGS" or
            "LIKE" or "ILIKE" or "BETWEEN" or "FORMAT" or "CASE" or "THEN" or "ELSE" or "WHEN" or "END" or
            "ALL" or "WINDOW" or "FETCH" or "FOR" or "RETURNING" or "INTERSECT" or "EXCEPT";
    }

    private static Revision Parse(TextSnapshot snapshot, Schema schema, CancellationToken token)
    {
        if (snapshot.Length > 65_536)
            return Notice("SQL analysis size limit reached.", "sql.limit");
        var text = snapshot.GetText();
        Dialect dialect = schema.Catalog.Dialect == SqlDialect.PostgreSql ? new PostgreSqlDialect() : new ClickHouseDialect();
        IList<Token> stream;
        try { stream = new Tokenizer().Tokenize(text, dialect); }
        catch (TokenizeException error)
        {
            var at = snapshot.Clamp(new((int)error.Line - 1, (int)error.Column - 1));
            return new(new() { Diagnostics = [new(new(snapshot.GetOffset(at), 0), "Incomplete SQL literal.")
                { Code = "sql.literal" }] });
        }

        var words = new List<Part>();
        var colors = new List<SyntaxToken>();
        int depth = 0;
        for (int i = 0; i < stream.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            int start = Offset(stream[i]);
            int end = i + 1 == stream.Count ? snapshot.Length : Offset(stream[i + 1]);
            if (end <= start) continue;
            var span = new TextSpan(start, end - start);
            if (stream[i] is Whitespace space)
            {
                if (space.Prefix is { Length: > 0 }) colors.Add(new(span, TokenKind.Comment));
                continue;
            }
            if (stream[i] is LeftParen && ++depth > 64 || words.Count >= 8192)
                return Notice("SQL complexity limit reached.", "sql.limit");
            if (stream[i] is RightParen) depth--;
            string? name = stream[i] is Word word
                ? word.QuoteStyle is null && schema.Catalog.Dialect == SqlDialect.PostgreSql
                    ? word.Value.ToLowerInvariant() : word.Value
                : null;
            words.Add(new(stream[i], span, name));
        }

        var scope = new SqlScope(schema, words);
        var problems = new List<Diagnostic>();
        scope.Bind(snapshot, colors, problems, token);
        var result = new LanguageAnalysis
        {
            Tokens = [.. colors.OrderBy(t => t.Span.Start)],
            Diagnostics = [.. problems.OrderBy(d => d.Span.Start).Take(100)]
        };
        return new(result, scope, text, dialect);

        int Offset(Token item)
        {
            int line = (int)item.Location.Line - 1;
            int column = (int)item.Location.Column - 1;
            return snapshot.GetOffset(new(line, Math.Min(column, snapshot.GetLineLength(line))));
        }

        static Revision Notice(string message, string code) =>
            new(new() { Diagnostics = [new(default, message, DiagnosticSeverity.Information) { Code = code }] });
    }
}
