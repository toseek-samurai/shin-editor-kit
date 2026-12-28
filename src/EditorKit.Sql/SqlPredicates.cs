using System.Collections.Immutable;
using EditorKit.Core;
using SqlParser;
using SqlParser.Ast;
using SqlParser.Dialects;
using SqlParser.Tokens;
using static EditorKit.Sql.SqlLanguage;

namespace EditorKit.Sql;

internal static class SqlPredicates
{
    public static void Analyze(TextSnapshot snapshot, string text, Dialect dialect, SqlScope scope,
        ISqlValidator[] rules, List<Diagnostic> problems, CancellationToken token)
    {
        if (rules.Length == 0 && (!scope.Catalog.AdviseIndexes || scope.Catalog.Dialect != SqlDialect.PostgreSql)) return;
        if (!scope.CanValidate && rules.Length == 0) return;
        var parts = scope.Parts;
        var input = ParserInput(text, parts, scope.Catalog.Dialect);
        Query query;
        try
        {
            var statements = new Parser().ParseSql(input, dialect, new ParserOptions { RecursionLimit = 64 });
            if (statements.Count != 1 || statements[0] is not Statement.Select statement) return;
            query = statement.Query;
        }
        catch (ParserException) { return; }
        catch (TokenizeException) { return; }
        if (query.With is not null || query.Body is not SetExpression.SelectExpression body) return;
        var filters = ImmutableArray.CreateBuilder<SqlFilter>();
        var select = body.Select;
        if (scope.CanValidate && select.From is { } sources)
        {
            int cursor = 0;
            foreach (var source in sources)
            {
                if (source.Joins is null) continue;
                foreach (var join in source.Joins)
                    if (join.JoinOperator is JoinOperator.ConstrainedJoinOperator { JoinConstraint: JoinConstraint.On on })
                        Collect("ON", on.Expression, ref cursor);
            }
            if (select.PreWhere is not null) Collect("PREWHERE", select.PreWhere, ref cursor);
            if (select.Selection is not null) Collect("WHERE", select.Selection, ref cursor);
        }
        var context = new SqlValidationContext(snapshot, scope.Catalog, filters.ToImmutable())
        {
            Sources = rules.Length == 0 ? [] : scope.Sources,
            Wildcards = rules.Length == 0 ? [] : Wildcards(select, parts)
        };
        if (context.Catalog is { Dialect: SqlDialect.PostgreSql, AdviseIndexes: true })
            CheckKeys(context, problems, token);
        foreach (var rule in rules)
        {
            token.ThrowIfCancellationRequested();
            foreach (var item in rule.Validate(context, token).Take(100))
            {
                token.ThrowIfCancellationRequested();
                if (problems.Count >= 100) return;
                if (item.Span.Fits(snapshot.Length) && (item.Fix is null || item.Fix.Snapshot == snapshot))
                    problems.Add(item);
            }
        }

        // The parser does not attach offsets to identifiers. Align its conjuncts with
        // ordered token runs; discard the whole clause if the two do not agree.
        void Collect(string clause, Expression condition, ref int cursor)
        {
            while (cursor < parts.Count && !parts[cursor].Is(clause)) cursor++;
            if (cursor == parts.Count) return;
            int first = ++cursor;
            var starts = new List<int> { first };
            for (; cursor < parts.Count; cursor++)
            {
                var part = parts[cursor];
                if (part.Is("where") || part.Is("join") || part.Is("group") || part.Is("order") ||
                    part.Is("having") || part.Is("limit") || part.Is("settings")) break;
                if (part.Is("and")) starts.Add(cursor + 1);
            }

            var expressions = new List<Expression>();
            var pending = new Stack<Expression>();
            pending.Push(condition);
            while (pending.TryPop(out var node))
            {
                token.ThrowIfCancellationRequested();
                switch (node)
                {
                    case Expression.Nested nested: pending.Push(nested.Expression); break;
                    case Expression.BinaryOp { Op: BinaryOperator.And } and:
                        pending.Push(and.Right);
                        pending.Push(and.Left);
                        break;
                    default: expressions.Add(node); break;
                }
            }
            if (expressions.Count != starts.Count) return;
            for (int i = 0; i < expressions.Count; i++)
            {
                if (expressions[i] is not Expression.BinaryOp binary || binary.Op is not
                    (BinaryOperator.Eq or BinaryOperator.Lt or BinaryOperator.Gt or BinaryOperator.GtEq or BinaryOperator.LtEq))
                    continue;
                int start = starts[i];
                int end = i + 1 < starts.Count ? starts[i + 1] - 1 : cursor;
                while (start < end && parts[start].Token is LeftParen) start++;
                int op = start;
                while (op < end && parts[op].Token is not
                    (Equal or LessThan or GreaterThan or GreaterThanOrEqual or LessThanOrEqual)) op++;
                if (op >= end) continue;
                if (Comparable(binary.Right)) Column(binary.Left, binary.Right, start, op);
                if (Comparable(binary.Left)) Column(binary.Right, binary.Left, op + 1, end);

                void Column(Expression expr, Expression other, int at, int limit)
                {
                    if (at >= limit) return;
                    string? alias = null;
                    if (expr is Expression.CompoundIdentifier { Idents.Count: 2 })
                    {
                        if (at + 2 >= limit || parts[at + 1].Token is not Period || parts[at].Name is not { } name) return;
                        alias = name;
                        at += 2;
                    }
                    else if (expr is not Expression.Identifier) return;
                    var resolved = scope.Resolve(alias, parts[at], clause, binary.Op == BinaryOperator.Eq,
                        other is Expression.LiteralValue or Expression.Cast);
                    if (resolved is not null) filters.Add(resolved);
                }
            }
        }
    }

    private static ImmutableArray<TextSpan> Wildcards(Select select, IReadOnlyList<Part> parts)
    {
        if (!select.Projection.Any(p => p is SelectItem.Wildcard or SelectItem.QualifiedWildcard)) return [];
        var result = ImmutableArray.CreateBuilder<TextSpan>();
        int depth = 0, item = 0;
        for (int i = 1; i < parts.Count && item < select.Projection.Count; i++)
        {
            var part = parts[i];
            if (part.Token is LeftParen) depth++;
            if (part.Token is RightParen) depth--;
            if (depth != 0) continue;
            if (part.Is("from")) break;
            if (part.Token is Comma) item++;
            else if (part.Token is Multiply &&
                     select.Projection[item] is SelectItem.Wildcard or SelectItem.QualifiedWildcard)
                result.Add(part.Span);
        }
        return result.ToImmutable();
    }

    private static bool Comparable(Expression expression) => expression is Expression.Identifier or
        Expression.CompoundIdentifier or Expression.LiteralValue or Expression.Cast { Expression: Expression.LiteralValue };

    private static string ParserInput(string text, IReadOnlyList<Part> parts, SqlDialect dialect)
    {
        char[]? copy = null;
        for (int i = 1; i < parts.Count; i++)
        {
            // Match the existing template hole stand-in only in operand position.
            // Preserve source width and leave PostgreSQL JSON operators untouched.
            var previous = parts[i - 1];
            if (parts[i].Token is Question && (previous.Is("select") ||
                previous.Token is Equal or Comma or LeftParen or LessThan or GreaterThan or GreaterThanOrEqual or LessThanOrEqual))
                (copy ??= text.ToCharArray())[parts[i].Span.Start] = '0';
            if (dialect == SqlDialect.ClickHouse && parts[i].Is("final"))
                (copy ??= text.ToCharArray()).AsSpan(parts[i].Span.Start, parts[i].Span.Length).Fill(' ');
        }
        return copy is null ? text : new string(copy);
    }

    private static void CheckKeys(SqlValidationContext context, List<Diagnostic> diagnostics, CancellationToken token)
    {
        var equalities = context.Filters.Where(f => f.Equality).Select(f => (f.Alias, f.Column.Name)).ToHashSet();
        var fixedKeys = context.Filters.Where(f => f is { Equality: true, ComparedToValue: true, Clause: "WHERE" })
            .Select(f => (f.Alias, f.Column.Name)).ToHashSet();
        foreach (var filter in context.Filters)
        {
            token.ThrowIfCancellationRequested();
            if (diagnostics.Count >= 100) return;
            if (!filter.Table.IsPhysical || filter.Table.Indexes is not { } indexes ||
                indexes.Any(index => CoversOrUncertain(index, filter))) continue;
            diagnostics.Add(new(filter.Range,
                $"No matching leading index key in the catalog for {filter.Table.QualifiedName}.{filter.Column.Name}.",
                DiagnosticSeverity.Warning) { Code = "NO_INDEX_FOR_FILTER" });
        }

        bool CoversOrUncertain(SqlIndex index, SqlFilter field)
        {
            if (!index.IsUsable) return false;
            if (!index.IsSimpleBTree) return true;
            if (index.IsUnique && index.Keys.All(key => fixedKeys.Contains((field.Alias, key)))) return true;
            foreach (var key in index.Keys)
            {
                if (key == field.Column.Name) return true;
                if (!equalities.Contains((field.Alias, key))) return false;
            }
            return false;
        }
    }
}
