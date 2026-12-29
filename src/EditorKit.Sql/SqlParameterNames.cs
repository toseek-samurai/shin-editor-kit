using System.Collections.Immutable;
using EditorKit.Core;

namespace EditorKit.Sql;

// Index only host-declared names. Child proposals replace one member, never
// the leading colon or the next cast. The dialect lexer owns code boundaries.
internal sealed class SqlParameterNames
{
    private readonly Dictionary<string, SqlParameter[]> children;
    public SqlParameter[] Roots => children.GetValueOrDefault("") ?? [];

    public SqlParameterNames(ImmutableArray<SqlParameter> parameters)
    {
        var names = new Dictionary<string, SqlParameter>(StringComparer.Ordinal);
        foreach (var parameter in parameters)
        {
            var path = parameter.Name;
            names[path] = parameter;
            while (path.LastIndexOf('.') is > 0 and var dot)
            {
                path = path[..dot];
                if (!names.TryAdd(path, new(path, "namespace"))) break;
            }
        }
        children = names.Values.GroupBy(p => p.Name[..Math.Max(0, p.Name.LastIndexOf('.'))])
            .ToDictionary(g => g.Key, g => g.Select(p => p with { Name = p.Name[(p.Name.LastIndexOf('.') + 1)..] }).ToArray());
    }

    public ImmutableArray<CompletionItem>? Members(CompletionRequest request, LanguageAnalysis analysis)
    {
        var snapshot = request.Snapshot;
        if (children.Count <= 1 || (uint)request.Offset > snapshot.Length || snapshot.Length > 65_536) return null;
        var caret = snapshot.GetPoint(request.Offset);
        var line = snapshot.GetLine(caret.Line);
        int start = caret.Column;
        while (start > 0 && (Part(line[start - 1]) || line[start - 1] == '.')) start--;
        if (start == 0 || line[start - 1] != ':' || start >= 2 && line[start - 2] == ':') return null;
        var path = line.AsSpan(start, caret.Column - start);
        int first = path.IndexOf('.');
        if (first <= 0) return null;
        int offset = request.Offset - caret.Column + start;
        int index = analysis.FirstTokenAt(offset);
        if (index == analysis.Tokens.Length || analysis.Tokens[index].Kind != TokenKind.Parameter ||
            analysis.Tokens[index].Span != new TextSpan(offset, first)) return [];

        int dot = start + path.LastIndexOf('.');
        if (!children.TryGetValue(line[start..dot], out var list)) return [];
        int end = caret.Column;
        while (end < line.Length && Part(line[end])) end++;
        var prefix = line[(dot + 1)..caret.Column];
        var span = new TextSpan(request.Offset - prefix.Length, end - dot - 1);
        return [.. list.Where(m => m.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Take(100).Select(m => new CompletionItem(m.Name, span, m.Name, m.DataType, m.Description))];

        static bool Part(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';
    }
}
