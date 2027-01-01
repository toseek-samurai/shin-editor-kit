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
        return new(provider, provider) { CodeActions = provider };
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

    private sealed class Provider(Schema schema, ISqlValidator[] rules) : ILanguageAnalyzer, ISqlCompletionProvider, ICodeActionProvider
    {
        private readonly LanguageRevisionCache<Revision> cache = new((source, token) => Parse(source, schema, token));

        public bool IsTrigger(char typed) => typed is '.' or ':' or '_' || char.IsLetterOrDigit(typed);

        public ValueTask<ImmutableArray<QuickFix>> GetActionsAsync(TextSnapshot snapshot, TextSpan range, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!range.Fits(snapshot.Length)) return new(ImmutableArray<QuickFix>.Empty);
            var revision = cache.Get(snapshot, token);
            if (revision.Scope == null) return new(ImmutableArray<QuickFix>.Empty);
            var upper = new List<TextEdit>();
            var lower = new List<TextEdit>();
            foreach (var item in revision.Base.Tokens)
            {
                token.ThrowIfCancellationRequested();
                var span = item.Span;
                if (item.Kind != TokenKind.Keyword || !(range.Length == 0 ? span.Contains(range.Start) :
                    span.Start >= range.Start && span.End <= range.End)) continue;
                var from = snapshot.GetPoint(span.Start);
                var to = snapshot.GetPoint(span.End);
                string word = snapshot.GetText(from, to);
                if (!Part.Keyword(word)) continue;
                if (word.ToUpperInvariant() != word) upper.Add(new(from, to, word.ToUpperInvariant()));
                if (word.ToLowerInvariant() != word) lower.Add(new(from, to, word.ToLowerInvariant()));
                if (upper.Count > 128 || lower.Count > 128) return new(ImmutableArray<QuickFix>.Empty);
            }
            var result = ImmutableArray.CreateBuilder<QuickFix>();
            if (upper.Count > 0) result.Add(new("Uppercase keywords", snapshot, upper.ToArray()));
            if (lower.Count > 0) result.Add(new("Lowercase keywords", snapshot, lower.ToArray()));
            return new(result.ToImmutable());
        }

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
        int endOfCode = text.Length;
        Diagnostic? incomplete = null;
        var input = LexerInput(text);
        try { stream = new Tokenizer().Tokenize(input, dialect); }
        catch (TokenizeException error)
        {
            // SqlParserCS discards its stream on an incomplete token. Try the prefix once.
            token.ThrowIfCancellationRequested();
            int offset = error.Line > snapshot.LineCount ? text.Length :
                snapshot.GetOffset(snapshot.Clamp(new((int)error.Line - 1, (int)error.Column - 1)));
            endOfCode = IncompleteStart(text, offset);
            var description = endOfCode >= 0 && text.AsSpan(endOfCode).StartsWith("/*", StringComparison.Ordinal)
                ? "Incomplete SQL comment." : "Incomplete SQL literal.";
            incomplete = new(new(endOfCode < 0 ? offset : endOfCode, 0), description) { Code = "sql.literal" };
            if (endOfCode < 0) return new(new() { Diagnostics = [incomplete] });
            try { stream = new Tokenizer().Tokenize(input.AsSpan(0, endOfCode), dialect); }
            catch (TokenizeException) { return new(new() { Diagnostics = [incomplete] }); }
        }

        var words = new List<Part>();
        var colors = new List<SyntaxToken>();
        int depth = 0;
        for (int i = 0; i < stream.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            int start = Offset(stream[i]);
            if (stream[i] is HexStringLiteral && start > 0 && text[start] == '&' && input[start] == 'X')
                start--;
            int end = i + 1 == stream.Count ? endOfCode : Offset(stream[i + 1]);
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
            if (name != null && !ReferenceEquals(input, text) &&
                !input.AsSpan(start, span.Length).SequenceEqual(text.AsSpan(start, span.Length)))
            {
                var original = text.AsSpan(start, span.Length);
                if (TakeName(ref original, schema.Catalog.Dialect, out var restored)) name = restored;
            }
            words.Add(new(stream[i], span, name));
        }

        var scope = new SqlScope(schema, words);
        var problems = new List<Diagnostic>();
        scope.Bind(snapshot, colors, problems, token, lexicalOnly: incomplete != null);
        if (incomplete != null)
        {
            var comment = text.AsSpan(endOfCode).StartsWith("/*", StringComparison.Ordinal);
            colors.Add(new(new(endOfCode, text.Length - endOfCode), comment ? TokenKind.Comment : TokenKind.String));
            problems.Add(incomplete);
        }
        var result = new LanguageAnalysis
        {
            Tokens = [.. colors.OrderBy(t => t.Span.Start)],
            Diagnostics = [.. problems.OrderBy(d => d.Span.Start).Take(100)]
        };
        return incomplete == null ? new(result, scope, input, dialect) : new(result);

        int Offset(Token item)
        {
            int line = (int)item.Location.Line - 1;
            int column = (int)item.Location.Column - 1;
            return snapshot.GetOffset(new(line, Math.Min(column, snapshot.GetLineLength(line))));
        }

        static Revision Notice(string message, string code) =>
            new(new() { Diagnostics = [new(default, message, DiagnosticSeverity.Information) { Code = code }] });
    }

    // Both the token pass and the advisory parser use this same-width shadow.
    // Neither needs decoded values or the return type of a JSON expression.
    private static string LexerInput(string text)
    {
        char[]? copy = null;
        for (int i = 1; i < text.Length; i++)
        {
            // SqlParserCS 0.6.5 consumes one extra character after ->>. Use the
            // two-character JSON operator and a separator, never the next operand.
            if (text[i] == '>' && i >= 2 && text[i - 1] == '>' && text[i - 2] == '-')
                (copy ??= text.ToCharArray())[i] = ' ';

            // Its E and U& decoder can keep reading past EOF. The X reader
            // handles backslash escapes without calling that decoder.
            if (text[i] != '\'') continue;
            if (text[i - 1] is 'E' or 'e')
                (copy ??= text.ToCharArray())[i - 1] = 'X';
            else if (text[i - 1] == '&' && i >= 2 && text[i - 2] is 'U' or 'u')
                " X".CopyTo((copy ??= text.ToCharArray()).AsSpan(i - 2));
        }
        return copy == null ? text : new string(copy);
    }

    private static int IncompleteStart(string text, int offset)
    {
        // Ordinary quoted tokens report their opener. Block comments and
        // dollar-quoted strings report EOF instead. The lexer verifies the cut.
        if (offset < text.Length && text[offset] == '\'')
        {
            if (offset >= 2 && text[offset - 1] == '&' && text[offset - 2] is 'U' or 'u') return offset - 2;
            if (offset >= 1 && text[offset - 1] is 'E' or 'e' or 'X' or 'x' or 'N' or 'n') return offset - 1;
        }
        if (offset < text.Length - 1 || offset < text.Length && text[offset] is '\'' or '"' or '\u0060') return offset;
        int comment = text.LastIndexOf("/*", StringComparison.Ordinal);
        int dollar = text.LastIndexOf('$');
        if (dollar <= comment || dollar < 1) return comment;
        int i = dollar - 1;
        while (i >= 0 && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i--;
        return i >= 0 && text[i] == '$' ? i : comment;
    }
}
