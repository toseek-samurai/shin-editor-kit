using System.Text.Json;
using Acornima;
using Acornima.Ast;
using EditorKit.Core;

namespace EditorKit.JavaScript;

// A declaration list is not a closed world. Check only direct reads of records
// for which the host explicitly supplied a complete set of properties.
internal sealed class HostReferences(JavaScriptContext context, TextSnapshot snapshot, CancellationToken token)
{
    private readonly Dictionary<Node, HashSet<string>> declarations = [];
    private readonly Stack<HashSet<string>> scopes = [];
    private readonly HashSet<string> changed = new(StringComparer.Ordinal);
    private readonly Dictionary<int, string> hints = [];
    private readonly Dictionary<string, JavaScriptMember[]?> fields = new(StringComparer.Ordinal);
    private int remaining = 16_384;

    // Collect the parser's final scopes first, including hoisted bindings declared after a use.
    public void Observe(Node node, in OnNodeContext info)
    {
        if (info.HasScope)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            Collect(info.Scope, names);
            if (node is IFunction { Id: { } name }) names.Add(name.Name);
            if (names.Count != 0) declarations[node] = names;
        }
        var target = node switch
        {
            AssignmentExpression assignment => assignment.Left,
            UpdateExpression update => update.Argument,
            UnaryExpression { Operator: Operator.Delete } deletion => deletion.Argument,
            _ => null
        };
        while (target is MemberExpression member) target = member.Object;
        if (target is Identifier root) changed.Add(root.Name);
    }

    internal static void Collect(in Scope scope, HashSet<string> names)
    {
        foreach (var id in scope.VarVariables) names.Add(id.Name);
        foreach (var id in scope.LexicalVariables) names.Add(id.Name);
        foreach (var id in scope.Functions) names.Add(id.Name);
    }

    public void Check(Node program, List<SyntaxToken> colors, List<Diagnostic> issues)
    {
        Visit(program, issues, 0);
        if (hints.Count == 0) return;
        for (int i = 0; i < colors.Count; i++)
            if (hints.TryGetValue(colors[i].Span.Start, out var hint))
                colors[i] = colors[i] with { Hover = hint };
    }

    private void Visit(Node node, List<Diagnostic> issues, int depth)
    {
        token.ThrowIfCancellationRequested();
        if (--remaining < 0 || depth > 64 || issues.Count >= 32 || node is WithStatement) return;
        if (declarations.TryGetValue(node, out var names)) scopes.Push(names);
        if (node is MemberExpression member) Read(member, issues);
        foreach (var child in node.ChildNodes) Visit(child, issues, depth + 1);
        if (names != null) scopes.Pop();
    }

    private bool Local(string name) => changed.Contains(name) || scopes.Any(scope => scope.Contains(name));

    private JavaScriptMember[]? Members(string parent)
    {
        if (fields.TryGetValue(parent, out var cached)) return cached;
        var list = context.Children(parent).DistinctBy(m => m.Name).Take(257).ToArray();
        return fields[parent] = list.Length > 256 ? null : list;
    }

    private void Read(MemberExpression access, List<Diagnostic> issues)
    {
        string? key = access.Property switch
        {
            Identifier id when !access.Computed => id.Name,
            StringLiteral literal when access.Computed => literal.Value,
            _ => null
        };
        if (key is not { Length: > 0 and <= 128 } ||
            key is "constructor" or "__proto__" or "toString" or "valueOf" or "hasOwnProperty" or
                "propertyIsEnumerable" or "isPrototypeOf" or "toLocaleString") return;

        var path = StaticPath(access.Object, 0);
        if (path == null) return;
        string parent = path[..Math.Max(0, path.LastIndexOf('.'))];
        var record = Members(parent)?.FirstOrDefault(m => m.Key == null && m.Path == path);
        if (record == null && access.Object is Identifier root && !context.HasRoot(path) && Members("") is { } roots)
        {
            var candidate = Suggest(path, roots.Where(m => m.AdditionalProperties == false &&
                !Local(m.Path) && Members(m.Path)?.Any(c => c.Name == key) == true));
            if (candidate != null) Warn(root, "js.name", $"Unknown host name '{path}'.", candidate, issues);
            return;
        }
        if (record == null || Members(path) is not { } members) return;
        var field = members.FirstOrDefault(m => m.Name == key);
        if (field != null)
        {
            hints[access.Property.Start] = key + ": " + field.Type +
                (string.IsNullOrWhiteSpace(field.Description) ? "" : "\n" + field.Description);
            return;
        }
        if (record.AdditionalProperties != false) return;
        var replacement = Suggest(key, members.Where(m => access.Computed || JavaScriptContext.IsIdentifier(m.Name)));
        Warn(access.Property, "js.member", $"Unknown property '{key}' on '{path}'.", replacement, issues);
    }

    private string? StaticPath(Node node, int depth)
    {
        if (depth >= 12) return null;
        if (node is Identifier root) return Local(root.Name) ? null : root.Name;
        if (node is ChainExpression chain) return StaticPath(chain.Expression, depth + 1);
        if (node is not MemberExpression member || StaticPath(member.Object, depth + 1) is not { } path) return null;
        return member.Property switch
        {
            Identifier key when !member.Computed => path + "." + key.Name,
            NumericLiteral index when index.Value >= 0 && double.IsInteger(index.Value) => path + "[]",
            _ => null
        };
    }

    private void Warn(Node site, string code, string message, string? suggestion, List<Diagnostic> issues)
    {
        QuickFix? fix = null;
        if (suggestion != null)
        {
            var text = site is StringLiteral ? JsonSerializer.Serialize(suggestion) : suggestion;
            fix = new($"Use {suggestion}", snapshot, new TextEdit(snapshot.GetPoint(site.Start), snapshot.GetPoint(site.End), text));
            message += $" Did you mean '{suggestion}'?";
        }
        issues.Add(new(new(site.Start, site.End - site.Start), message, DiagnosticSeverity.Warning) { Code = code, Fix = fix });
    }

    private static string? Suggest(string key, IEnumerable<JavaScriptMember> fields)
    {
        if (key.Length is < 3 or > 64) return null;
        string? match = null;
        foreach (var field in fields)
        {
            if (field.Name.Length < 3 || !Near(key, field.Name)) continue;
            if (match != null) return null;
            match = field.Name;
        }
        return match;
    }

    // At most one substitution, insertion, deletion or adjacent transposition.
    private static bool Near(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        if (Math.Abs(a.Length - b.Length) > 1) return false;
        int i = a.CommonPrefixLength(b);
        a = a[i..];
        b = b[i..];
        if (a.Length != b.Length) return a.Length < b.Length ? a.SequenceEqual(b[1..]) : a[1..].SequenceEqual(b);
        return a.Length > 0 && a[1..].SequenceEqual(b[1..]) ||
            a.Length > 1 && a[0] == b[1] && a[1] == b[0] && a[2..].SequenceEqual(b[2..]);
    }
}
