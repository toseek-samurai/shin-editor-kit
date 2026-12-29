using SqlParser.Tokens;
using static EditorKit.Sql.SqlLanguage;

namespace EditorKit.Sql;

// Completion must tolerate an unfinished expression such as "select t.". Use the
// dialect tokenizer, not a repaired SQL string: every span stays in the host revision.
// The resulting scope is never passed to the physical-index validators.
internal sealed class SqlQueryBlocks(List<Part> words, int at, CancellationToken token)
{
    private int budget = 128;
    private sealed record Block(List<Part> Words, Dictionary<string, SqlTable> Visible, Dictionary<int, SqlTable> Derived);
    private Block? active;

    public static SqlScope? At(Schema schema, List<Part> words, int at, CancellationToken token)
    {
        if (words.Count == 0 || words.SkipLast(1).Any(p => p.Token is SemiColon)) return null;
        var parser = new SqlQueryBlocks(words, at, token);
        parser.Read(0, words.Count, [], true, 0);
        if (parser.budget < 0 || parser.active is not { } block) return null;
        var scope = new SqlScope(schema, block.Words, block.Visible, block.Derived);
        scope.BindForCompletion();
        return scope;
    }

    private Block? Read(int start, int end, Dictionary<string, SqlTable> outer, bool containsCaret, int depth)
    {
        token.ThrowIfCancellationRequested();
        if (start >= end || depth > 24 || budget < 0) return null;
        var locals = new Dictionary<string, SqlTable>(outer, StringComparer.Ordinal);
        if (words[start].Is("with"))
        {
            var declared = new HashSet<string>(StringComparer.Ordinal);
            start++;
            while (start < end)
            {
                if (!words[start].Identifier) return null;
                string name = words[start++].Name!;
                if (!declared.Add(name)) return null;
                var names = new List<string>();
                if (start < end && words[start].Token is LeftParen)
                {
                    int close = Close(start, end);
                    while (++start < close)
                    {
                        if (!words[start].Identifier) return null;
                        names.Add(words[start].Name!);
                        if (++start == close) break;
                        if (words[start].Token is not Comma) return null;
                    }
                    start = close + 1;
                }
                if (start + 1 >= end || !words[start].Is("as") || words[start + 1].Token is not LeftParen)
                    return null;
                int open = start + 1, last = Close(open, end);
                bool here = containsCaret && Inside(open, last);
                var sub = Read(open + 1, last, locals, here, depth + 1);
                if (here || last >= end || sub is null) return null;
                locals[name] = Project(name, sub.Words, names);
                start = last + 1;
                if (start >= end || words[start].Token is not Comma) break;
                start++;
            }
        }

        Block? first = null;
        while (start < end && words[start].Is("select"))
        {
            token.ThrowIfCancellationRequested();
            if (--budget < 0) return null;
            var block = new Block([], locals, []);
            first ??= block; // Set-operation output names come from the first branch.
            int i = start, level = 0;
            while (i < end)
            {
                var part = words[i];
                if (level == 0 && (part.Is("union") || part.Is("intersect") || part.Is("except"))) break;
                if (part.Token is LeftParen && i + 1 < end && (words[i + 1].Is("select") || words[i + 1].Is("with")))
                {
                    int close = Close(i, end);
                    bool here = containsCaret && Inside(i, close);
                    var sub = Read(i + 1, close, locals, here, depth + 1);
                    if (here) return null;
                    int alias = close + 1;
                    if (alias < end && words[alias].Is("as")) alias++;
                    if (sub is not null && level == 0 && i > start && (words[i - 1].Is("from") ||
                        words[i - 1].Is("join") || words[i - 1].Token is Comma) &&
                        alias < end && words[alias].Identifier)
                    {
                        var declaration = words[alias];
                        block.Derived[declaration.Span.Start] = Project(declaration.Name!, sub.Words, []);
                        block.Words.Add(declaration);
                        i = alias + 1;
                        continue;
                    }
                    block.Words.Add(part);
                    if (close < end) block.Words.Add(words[close]);
                    i = close + 1;
                    continue;
                }
                if (part.Token is LeftParen) level++;
                else if (part.Token is RightParen && --level < 0) return null;
                block.Words.Add(part);
                i++;
            }
            if (containsCaret && at >= words[start].Span.Start && (i >= end || at <= words[i].Span.Start))
            {
                active = block;
                return first;
            }
            start = i + 1;
            if (start < end && (words[start].Is("all") || words[start].Is("distinct"))) start++;
        }
        return first;
    }

    private bool Inside(int open, int close) =>
        at >= words[open].Span.End && (close == words.Count || at <= words[close].Span.Start);

    private int Close(int open, int end)
    {
        int level = 1;
        for (int i = open + 1; i < end; i++)
        {
            if (words[i].Token is LeftParen) level++;
            if (words[i].Token is RightParen && --level == 0) return i;
        }
        return end;
    }

    private static SqlTable Project(string name, List<Part> parts, List<string> names)
    {
        if (names.Count == 0)
        {
            int start = 1, level = 0;
            if (start < parts.Count && (parts[start].Is("distinct") || parts[start].Is("all"))) start++;
            for (int i = start; i <= parts.Count; i++)
            {
                bool last = i == parts.Count || parts[i].Is("from") || parts[i].Token is SemiColon;
                if (level == 0 && (last || parts[i].Token is Comma))
                {
                    // Only explicit aliases or simple projected column names. Never expand a guessed star.
                    if (i > start && parts[i - 1].Identifier && (i == start + 1 ||
                        parts[i - 2].Is("as") || i == start + 3 && parts[start].Identifier && parts[start + 1].Token is Period))
                        names.Add(parts[i - 1].Name!);
                    if (last) break;
                    start = i + 1;
                }
                if (i == parts.Count) break;
                if (parts[i].Token is LeftParen) level++;
                if (parts[i].Token is RightParen) level--;
            }
        }
        var columns = names.GroupBy(n => n, StringComparer.Ordinal).Where(g => g.Count() == 1).Select(g => new SqlColumn(g.Key));
        return new(name, [.. columns]) { IsPhysical = false, ColumnsComplete = false };
    }
}
