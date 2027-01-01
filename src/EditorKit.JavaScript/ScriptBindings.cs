using Acornima;
using Acornima.Ast;
using EditorKit.Core;

namespace EditorKit.JavaScript;

// Infer only statically known names. Do not evaluate an expression to discover its type.
internal sealed class ScriptBindings(JavaScriptContext context)
{
    internal readonly record struct Binding(JavaScriptFunction? Result, string Member, ReturnValue? Local = null,
        IFunction? Helper = null);
    private readonly Stack<Dictionary<string, Binding?>> scopes = new([new(StringComparer.Ordinal)]);

    public void Delimiter(char c)
    {
        if (c == '{') scopes.Push(new(StringComparer.Ordinal));
        if (c == '}' && scopes.Count > 1) scopes.Pop();
    }

    internal bool Declared(string root) => scopes.Any(scope => scope.ContainsKey(root));

    public void Declare(Node target, ReturnValue value) => Assign(target, new(null, "", value));

    public void Declare(Identifier name, IFunction helper) => Assign(name, new(null, "", Helper: helper));

    public IFunction? Helper(Identifier name) =>
        Lookup(name.Name) is { Member.Length: 0, Helper: { } function } ? function : null;

    public void Write(Identifier target, ReturnValue? value)
    {
        foreach (var scope in scopes)
        {
            if (!scope.ContainsKey(target.Name)) continue;
            scope[target.Name] = value == null ? null : new(null, "", value);
            return;
        }
    }

    // Shapes are immutable after construction. Only the name slots can differ
    // across paths, so a fork shares the declarations and the host vocabulary.
    public ScriptBindings? Fork(ref int budget)
    {
        budget -= scopes.Sum(scope => scope.Count + 1);
        if (budget < 0) return null;
        var copy = new ScriptBindings(context);
        copy.scopes.Clear();
        foreach (var scope in scopes.Reverse()) copy.scopes.Push(new(scope, StringComparer.Ordinal));
        return copy;
    }

    public void Join(ScriptBindings other, Func<Binding, Binding, ReturnValue> combine)
    {
        foreach (var (scope, alternate) in scopes.Zip(other.scopes))
        {
            foreach (var (name, slot) in scope)
            {
                if (slot is not { } a) continue;
                if (alternate.GetValueOrDefault(name) is not { } b) { scope[name] = null; continue; }
                if (a.Member == b.Member && ReferenceEquals(a.Local, b.Local) && ReferenceEquals(a.Result, b.Result) &&
                    ReferenceEquals(a.Helper, b.Helper))
                    continue;
                scope[name] = new(null, "", combine(a, b));
            }
        }
    }

    public void InvalidateLocals()
    {
        foreach (var scope in scopes)
            foreach (var key in scope.Keys) scope[key] = null;
    }

    public static JavaScriptFunction? At(JavaScriptContext context, TextSnapshot snapshot, int offset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (snapshot.Length > FunctionBodyLanguage.MaxLength || (uint)offset > snapshot.Length) return null;
        JavaScriptFunction? result = null;
        var bindings = new ScriptBindings(context);
        var source = snapshot.GetText();
        var parser = new Parser(new ParserOptions
        {
            AllowReturnOutsideFunction = true, AllowAwaitOutsideFunction = true,
            OnToken = (in t) =>
            {
                token.ThrowIfCancellationRequested();
                if (t.End - t.Start == 1) bindings.Delimiter(source[t.Start]);
            },
            OnNode = (node, in _) =>
            {
                bindings.Observe(node);
                if (node is CallExpression call && call.Callee.Start <= offset && offset <= call.Callee.End)
                    result ??= bindings.Resolve(call);
            }
        });
        try { parser.ParseScript(source); }
        catch (ParseErrorException) { } // A complete call may precede an unfinished edit.
        return result;
    }

    internal JavaScriptFunction? Resolve(CallExpression call)
    {
        var parts = new Stack<string>();
        Node current = call.Callee;
        while (current is MemberExpression { Computed: false, Property: Identifier name } member)
        {
            parts.Push(name.Name);
            current = member.Object;
        }
        if (current is not Identifier root || Declared(root.Name)) return null;
        parts.Push(root.Name);
        return context.Function(string.Join(".", parts));
    }

    public JavaScriptFunction? Function(string path)
    {
        int dot = path.IndexOf('.');
        return Declared(dot < 0 ? path : path[..dot]) ? null : context.Function(path);
    }

    public void Observe(Node node, Func<Node, ReturnValue>? infer = null)
    {
        if (node is AssignmentExpression { Left: Identifier written }) Write(written, null);
        if (node is not VariableDeclarator declaration) return;
        if (declaration.Id is ArrayPattern targets &&
            declaration.Init is AwaitExpression { Argument: CallExpression batch } &&
            batch.Callee is MemberExpression { Computed: false, Object: Identifier { Name: "Promise" },
                Property: Identifier { Name: "all" } } &&
            !Declared("Promise") && !context.HasRoot("Promise") &&
            batch.Arguments.Count == 1 && batch.Arguments[0] is ArrayExpression items &&
            !items.Elements.Any(item => item is SpreadElement))
        {
            for (var i = 0; i < targets.Elements.Count; i++)
                if (targets.Elements[i] is { } target)
                    Assign(target, i < items.Elements.Count ? Call(items.Elements[i]) : null);
            return;
        }

        var binding = Value(declaration.Init);
        if (binding == null && infer != null && declaration.Init != null)
            binding = new(null, "", infer(declaration.Init));
        Assign(declaration.Id, binding);
    }

    public Binding? Value(Node? node, int depth = 0)
    {
        if (depth > 12) return null;
        return node switch
        {
            AwaitExpression awaited => Call(awaited.Argument),
            CallExpression call when Resolve(call) is { IsAsync: false } fn => new(fn, ""),
            Identifier id => Lookup(id.Name),
            ChainExpression chain => Value(chain.Expression, depth + 1),
            MemberExpression { Computed: false, Property: Identifier key } field
                when Value(field.Object, depth + 1) is { } parent => Child(parent, key.Name),
            MemberExpression { Computed: true, Property: NumericLiteral index } item
                when index.Value >= 0 && index.Value % 1 == 0 && Value(item.Object, depth + 1) is { } array =>
                array with { Member = array.Member + "[]" },
            _ => null
        };
    }

    private Binding? Lookup(string name)
    {
        foreach (var scope in scopes)
            if (scope.TryGetValue(name, out var found)) return found;
        return context.HasRoot(name) ? new(null, name) : null;
    }

    private Binding? Call(Node? node) =>
        node is CallExpression call && Resolve(call) is { } fn ? new(fn, "") : null;

    private static Binding Child(Binding parent, string key) =>
        parent with { Member = parent.Member.Length == 0 ? key : parent.Member + "." + key };

    private void Assign(Node target, Binding? binding)
    {
        if (target is Identifier single)
        {
            scopes.Peek()[single.Name] = binding is { Member.Length: <= 1024 } ? binding : null;
            return;
        }

        // Even an unknown source, rest or default introduces local names. Only follow
        // static object keys; the RHS of a default is not a declaration.
        var pending = new Stack<(Node Target, Binding? Value)>();
        pending.Push((target, binding));
        while (pending.TryPop(out var next))
        {
            switch (next.Target)
            {
                case Identifier id:
                    scopes.Peek()[id.Name] = next.Value is { Member.Length: <= 1024 } ? next.Value : null;
                    break;
                case ArrayPattern array:
                    foreach (var item in array.Elements)
                        if (item != null) pending.Push((item, null));
                    break;
                case ObjectPattern pattern:
                    foreach (var entry in pattern.Properties)
                        pending.Push((entry, next.Value));
                    break;
                case Property property:
                    Binding? child = property is { Computed: false, Key: Identifier key } &&
                        next.Value is { Member.Length: <= 1024 } parent ? Child(parent, key.Name) : null;
                    pending.Push((property.Value, child));
                    break;
                case AssignmentPattern assignment:
                    pending.Push((assignment.Left, null));
                    break;
                case RestElement rest:
                    pending.Push((rest.Argument, null));
                    break;
            }
        }
    }
}
