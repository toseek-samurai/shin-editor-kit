using System.Collections.Immutable;
using System.Text.Json;
using Acornima;
using Acornima.Ast;
using EditorKit.Core;
using Kind = EditorKit.Core.TokenKind;

namespace EditorKit.JavaScript;

// This grammar accepts return and await at the top level. ES modules keep their
// stricter grammar and their existing tagged-template provider.
internal sealed class FunctionBodyLanguage(JavaScriptContext context) :
    IJavaScriptAnalyzer, ICompletionProvider, ISignatureHelpProvider
{
    internal const int MaxLength = 65_536;
    private static readonly JavaScriptMember[] Keywords =
        new[] { "return", "await", "const", "let", "async", "function" }.Select(word => new JavaScriptMember(word, "keyword")).ToArray();

    public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (snapshot.Length > MaxLength) return new(new LanguageAnalysis
        {
            Diagnostics = [new(default, "JavaScript analysis size limit reached.", DiagnosticSeverity.Information)
                { Code = "js.limit" }]
        });
        List<SyntaxToken> colors = [];
        List<Diagnostic> issues = [];
        var references = context.CheckHostReferences ? new HostReferences(context, snapshot, token) : null;
        var parser = new Parser(new ParserOptions
        {
            AllowReturnOutsideFunction = true, AllowAwaitOutsideFunction = true,
            OnNode = references == null ? null : references.Observe,
            OnToken = (in Token t) =>
            {
                token.ThrowIfCancellationRequested();
                Kind? kind = t.Kind switch
                {
                    Acornima.TokenKind.Keyword or Acornima.TokenKind.NullLiteral or Acornima.TokenKind.BooleanLiteral => Kind.Keyword,
                    Acornima.TokenKind.NumericLiteral or Acornima.TokenKind.BigIntLiteral => Kind.Number,
                    Acornima.TokenKind.StringLiteral or Acornima.TokenKind.RegExpLiteral => Kind.String,
                    Acornima.TokenKind.Identifier => Kind.Variable,
                    _ => null
                };
                if (kind.HasValue && t.End > t.Start) colors.Add(new(new(t.Start, t.End - t.Start), kind.Value));
            },
            OnComment = (in Comment c) => colors.Add(new(new(c.Start, c.End - c.Start), Kind.Comment))
        });
        try
        {
            var program = parser.ParseScript(snapshot.GetText());
            if (context.OutputSchema is { ValueKind: JsonValueKind.Object } schema && schema.EnumerateObject().Any())
                JavaScriptReturns.Read(program, context, token)?.Check(schema, issues);
            references?.Check(program, colors, issues);
        }
        catch (ParseErrorException error)
        {
            var at = Math.Clamp(error.Error.Index, 0, snapshot.Length);
            issues.Add(new(new(at, at < snapshot.Length ? 1 : 0), error.Description) { Code = "js.syntax" });
        }
        return new(new LanguageAnalysis { Tokens = [.. colors.OrderBy(t => t.Span.Start)],
            Diagnostics = [.. issues.OrderBy(d => d.Span.Start)] });
    }

    public JavaScriptOutput? InferOutput(TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (snapshot.Length > MaxLength) return null;
        var bindings = new ScriptBindings(context);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        string text = snapshot.GetText();
        var parser = new Parser(new ParserOptions
        {
            AllowReturnOutsideFunction = true, AllowAwaitOutsideFunction = true,
            OnToken = (in Token t) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (t.End - t.Start == 1) bindings.Delimiter(text[t.Start]);
            },
            OnNode = (node, in _) =>
            {
                bindings.Observe(node);
                if (paths.Count < 64 && node is CallExpression call && bindings.Resolve(call) is { } fn)
                    paths.Add(fn.Path);
            }
        });
        try
        {
            var program = parser.ParseScript(text);
            var result = JavaScriptReturns.Read(program, context, cancellationToken)?.Describe();
            return result == null ? null : result with { CallPaths = [.. paths] };
        }
        catch (ParseErrorException) { return null; }
    }

    public bool IsTrigger(char typed) => typed is '.' or '{' or ',' || JavaScriptContext.IsPart(typed);

    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (request.Snapshot.Length > MaxLength || (uint)request.Offset > request.Snapshot.Length)
            return new(ImmutableArray<CompletionItem>.Empty);
        var code = request.Snapshot.GetText();
        int start = request.Offset, end = start;
        while (start > 0 && JavaScriptContext.IsPart(code[start - 1])) start--;
        while (end < code.Length && JavaScriptContext.IsPart(code[end])) end++;
        if (Inspect(code[..start], token) is not { } site) return new(ImmutableArray<CompletionItem>.Empty);
        var typed = code[start..request.Offset];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = ImmutableArray.CreateBuilder<CompletionItem>();
        var suffix = code.AsSpan(end).TrimStart();
        foreach (var member in Candidates(site))
        {
            token.ThrowIfCancellationRequested();
            string name = member.Name;
            if (member.Key == null && !JavaScriptContext.IsIdentifier(name) ||
                !name.StartsWith(typed, member.Key == null ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase) ||
                !seen.Add(name)) continue;

            int from = start;
            string insert = name;
            TextSpan? stop = null;
            string? description = member.Description;
            if (site.ArgumentKey)
            {
                if (member.Key != null) insert = JsonSerializer.Serialize(name);
                if (!suffix.StartsWith(":"))
                {
                    string value = member.Type switch
                    {
                        "object" => "{}",
                        "array" or "string[]" => "[]",
                        _ => site.Call!.Parameters[site.Argument].InitialValue ?? ""
                    };
                    int at = insert.Length + 2;
                    insert += ": " + value;
                    stop = value is "{}" or "[]" ? new TextSpan(at + 1, 0) : new TextSpan(at, value.Length);
                }
            }
            else if (member.Key != null)
            {
                if (start == 0 || code[start - 1] != '.') continue;
                if (start < 2 || code[start - 2] != '?') from--;
                insert = "[" + JsonSerializer.Serialize(name) + "]";
            }
            else if (site.Receiver?.Result == null && context.Function(member.Path) is { } function)
            {
                description = function.Signature(0).Label;
                if (!suffix.StartsWith("("))
                {
                    var arguments = function.Arguments;
                    insert += "(" + arguments + ")";
                    stop = new TextSpan(name.Length + 1, arguments.Length);
                }
            }
            var type = member.Required ? member.Type + " *" : member.Type;
            items.Add(new(name, new(from, end - from), insert, type, description, stop));
            if (items.Count >= 80) break;
        }
        return new(items.ToImmutable());
    }

    private IEnumerable<JavaScriptMember> Candidates(CallSite site)
    {
        if (site.ArgumentKey)
        {
            if (site.Call == null || site.Argument >= site.Call.Parameters.Length) return [];
            string pathPrefix = site.InputPrefix.TrimEnd('.');
            return site.Call.Parameters[site.Argument].Fields.Where(f => f.Parent == pathPrefix &&
                site.Keys?.Contains(f.Name) != true);
        }
        if (site.Receiver is { Result: { } result, Member: var path })
            return result.Results.Where(m => m.Parent == path);
        if (site.Receiver is { } receiver) return site.Shadowed(receiver.Member) ? [] : context.Children(receiver.Member);
        return context.Children("").Where(m => !site.Shadowed(m.Path)).Concat(Keywords);
    }

    public ValueTask<SignatureHelp?> GetSignatureAsync(TextSnapshot snapshot, int offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (snapshot.Length > MaxLength || (uint)offset > snapshot.Length ||
            Inspect(snapshot.GetText()[..offset], token) is not { Call: { } function } site)
            return new((SignatureHelp?)null);
        return new(function.Signature(site.Argument));
    }

    private sealed class CallSite
    {
        public ScriptBindings.Binding? Receiver;
        public JavaScriptFunction? Call;
        public string InputPrefix = "";
        public int Argument;
        public bool ArgumentKey;
        public HashSet<string>? Keys;
        public HashSet<string>? Locals;
        public bool Shadowed(string path)
        {
            if (Locals == null) return false;
            var end = path.AsSpan().IndexOfAny('.', '[');
            return Locals.Contains(end < 0 ? path : path[..end]);
        }
    }

    // Parse the prefix with a sentinel identifier: comments, literal text and unfinished
    // strings cannot contribute fake paths. The parser may stop at the unfinished call.
    private CallSite? Inspect(string prefix, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var site = new CallSite();
        var bindings = new ScriptBindings(context);
        var stack = new Stack<Frame>();
        bool atCode = false;
        string source = prefix + "__cursor";
        var parser = new Parser(new ParserOptions
        {
            AllowReturnOutsideFunction = true, AllowAwaitOutsideFunction = true,
            OnNode = (node, in info) =>
            {
                bindings.Observe(node);
                if (context.CheckHostReferences && node is Identifier && node.Start == prefix.Length)
                {
                    site.Locals = new(StringComparer.Ordinal);
                    foreach (ref readonly var scope in info.ScopeStack) HostReferences.Collect(scope, site.Locals);
                }
                if (node is MemberExpression { Computed: false, Property: Identifier key } field &&
                    key.Start == prefix.Length)
                    site.Receiver = bindings.Value(field.Object);
            },
            OnToken = (in Token t) =>
            {
                token.ThrowIfCancellationRequested();
                if (t.Start >= prefix.Length)
                {
                    if (t.Start == prefix.Length && t.Kind == Acornima.TokenKind.Identifier) atCode = true;
                    return;
                }
                if (stack.TryPeek(out var top) && top.ExpectKey)
                {
                    if (t.Kind is Acornima.TokenKind.Identifier or Acornima.TokenKind.StringLiteral or Acornima.TokenKind.Keyword)
                    {
                        top.Key = t.Value as string ?? source[t.Start..t.End];
                        (top.Keys ??= new(StringComparer.Ordinal)).Add(top.Key);
                    }
                    top.ExpectKey = false;
                }
                if (t.End - t.Start != 1) return;
                bindings.Delimiter(source[t.Start]);
                switch (source[t.Start])
                {
                    case '(' or '{' or '[': stack.Push(new(source[t.Start], t.Start)); break;
                    case ',' when top != null:
                        top.Commas++;
                        top.Key = null;
                        top.ExpectKey = top.Delimiter == '{';
                        break;
                    case ')' or '}' or ']' when stack.Count > 0: stack.Pop(); break;
                }
            }
        });
        try { parser.ParseScript(source); }
        catch (ParseErrorException) { }
        if (!atCode) return null;
        if (prefix.AsSpan().TrimEnd().EndsWith(".") && site.Receiver == null) return null;
        if (stack.TryPeek(out var inner) && inner.Delimiter == '{')
        {
            stack.Pop();
            while (stack.TryPeek(out var obj) && obj is { Delimiter: '{', Key: not null })
            {
                if (site.InputPrefix.Length > 1024) return null;
                site.InputPrefix = obj.Key + "." + site.InputPrefix;
                stack.Pop();
            }
        }
        if (stack.TryPeek(out var outer) && outer.Delimiter == '(')
        {
            var before = prefix.AsSpan(0, outer.Start).TrimEnd();
            int start = before.Length;
            while (start > 0 && (JavaScriptContext.IsPart(before[start - 1]) || before[start - 1] == '.')) start--;
            if (start == before.Length || start > 0 && before[start - 1] is ']' or '?') return site;
            var path = before[start..].ToString();
            site.Call = site.Shadowed(path) ? null : bindings.Function(path);
            site.ArgumentKey = inner is { Delimiter: '{', ExpectKey: true };
            site.Keys = inner?.Keys;
            site.Argument = outer.Commas;
        }
        return site;
    }

    private sealed class Frame(char delimiter, int start)
    {
        public char Delimiter => delimiter;
        public int Start => start;
        public bool ExpectKey = delimiter == '{';
        public string? Key;
        public int Commas;
        public HashSet<string>? Keys;
    }
}
