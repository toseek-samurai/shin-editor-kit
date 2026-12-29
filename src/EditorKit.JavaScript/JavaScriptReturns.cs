using Acornima;
using Acornima.Ast;
using EditorKit.Core;
using System.Text.Json;

namespace EditorKit.JavaScript;

internal sealed class JavaScriptReturns(JavaScriptContext context, CancellationToken token)
{
    private ScriptBindings bindings = new(context);
    private List<ReturnValue> values = [];
    private int callbackDepth;
    private int budget = 4096;
    private bool incomplete;

    public static JavaScriptReturns? Read(Script program, JavaScriptContext context, CancellationToken token)
    {
        var flow = new JavaScriptReturns(context, token);
        if (!flow.Statements(program.Body, 0)) flow.incomplete = true;
        return flow.budget < 0 ? null : flow;
    }

    public JavaScriptOutput? Describe() => ReturnSchema.Describe(values, incomplete, token);

    public void Check(JsonElement schema, List<Diagnostic> issues) =>
        ReturnSchema.Check(values, schema, issues, token);

    // Only walk the owning function. Stop at definite exits; never harvest a
    // nested callback's return or claim that an unsupported path was covered.
    private bool Statements(in NodeList<Statement> statements, int depth)
    {
        foreach (var item in statements)
            if (item is FunctionDeclaration { Id: { } name } helper) bindings.Declare(name, helper);
        foreach (var item in statements)
            if (Statement(item, depth)) return true;
        return false;
    }

    private bool Statement(Statement item, int depth)
    {
        token.ThrowIfCancellationRequested();
        if (--budget < 0 || depth > 32) { budget = -1; return true; }
        switch (item)
        {
            case ReturnStatement { Argument: { } expr }:
                values.Add(Infer(expr, 0, returned: true));
                return true;
            case ReturnStatement:
                incomplete = true;
                return true;
            case ThrowStatement:
                return true;
            case TryStatement { Finalizer: null, Handler: { } handler } attempt:
                return TryPaths(attempt.Block, handler, depth);
            case BlockStatement block:
                bindings.Delimiter('{');
                bool ends = Statements(block.Body, depth + 1);
                bindings.Delimiter('}');
                return ends;
            case IfStatement branch:
                if (branch.Test is BooleanLiteral literal)
                    return literal.Value ? Statement(branch.Consequent, depth + 1) :
                        branch.Alternate != null && Statement(branch.Alternate, depth + 1);
                return Branch(branch, depth);
            case VariableDeclaration declaration:
                foreach (var variable in declaration.Declarations)
                {
                    if (variable is { Id: Identifier id, Init: IFunction helper }) bindings.Declare(id, helper);
                    else bindings.Observe(variable, node => Infer(node, 0));
                }
                break;
            case ExpressionStatement { Expression: AssignmentExpression { Left: Identifier name } write }:
                bindings.Write(name, write.Operator == Operator.Assignment ? Infer(write.Right, 0) : null);
                break;
            case FunctionDeclaration or EmptyStatement:
                break;
            case ExpressionStatement { Expression: CallExpression call }
                when bindings.Resolve(call) is { PreservesBindings: true, IsAsync: false } &&
                     call.Arguments.All(argument => SimpleRead(argument)):
                break;
            case ExpressionStatement { Expression: CallExpression or AwaitExpression }:
                bindings.InvalidateLocals();
                break;
            default:
                Invalidate();
                break;
        }
        return false;
    }

    private bool Branch(IfStatement branch, int depth)
    {
        if (HasEffects(branch.Test, rejectCalls: false)) Invalidate();
        var alternate = bindings.Fork(ref budget);
        if (alternate == null) return true;
        bool exits = Statement(branch.Consequent, depth + 1);
        var consequent = bindings;
        bindings = alternate;
        bool otherExits = branch.Alternate != null && Statement(branch.Alternate, depth + 1);
        return Join(branch.Test, consequent, exits, otherExits);
    }

    private bool TryPaths(BlockStatement body, CatchClause handler, int depth)
    {
        var before = bindings.Fork(ref budget);
        if (before == null) return true;
        bool exits = Statement(body, depth + 1);
        var success = bindings;
        // The exception may precede any assignment in the try body.
        before.Join(success, (_, _) => new(handler, "unknown"));
        bindings = before;
        bindings.Delimiter('{');
        if (handler.Param != null) bindings.Declare(handler.Param, new(handler.Param, "unknown"));
        bool caught = Statement(handler.Body, depth + 1);
        bindings.Delimiter('}');
        return Join(body, success, exits, caught);
    }

    private bool Join(Node site, ScriptBindings consequent, bool exits, bool otherExits)
    {
        if (exits) return otherExits;
        if (!otherExits)
            consequent.Join(bindings, (a, b) => ReturnValue.Choice(site, Resolve(site, a, 0), Resolve(site, b, 0)));
        bindings = consequent;
        return false;
    }

    private bool HasEffects(Node node, bool rejectCalls, int depth = 0)
    {
        token.ThrowIfCancellationRequested();
        if (--budget < 0 || depth > 24 || node is AssignmentExpression or UpdateExpression or
            UnaryExpression { Operator: Operator.Delete } || rejectCalls && node is CallExpression)
            return true;
        foreach (var child in node.ChildNodes)
            if (HasEffects(child, rejectCalls, depth + 1)) return true;
        return false;
    }

    // An observer does not make nested calls, assignments or updates safe.
    private static bool SimpleRead(Node node, int depth = 0) => depth <= 12 && node switch
    {
        Identifier or NumericLiteral or StringLiteral or BooleanLiteral or NullLiteral => true,
        MemberExpression { Computed: false, Property: Identifier } access => SimpleRead(access.Object, depth + 1),
        MemberExpression { Computed: true, Property: NumericLiteral or StringLiteral } index =>
            SimpleRead(index.Object, depth + 1),
        _ => false
    };

    private void Invalidate()
    {
        incomplete = true;
        bindings.InvalidateLocals();
    }

    private ReturnValue Infer(Node node, int depth, bool returned = false)
    {
        token.ThrowIfCancellationRequested();
        if (--budget < 0 || depth > 12) return new(node, "unknown");
        ReturnValue Next(Node child) => Infer(child, depth + 1);
        switch (node)
        {
            case StringLiteral or TemplateLiteral: return new(node, "string");
            case BooleanLiteral: return new(node, "boolean");
            case NullLiteral: return new(node, "null");
            case NumericLiteral: return new(node, "number");
            case ConditionalExpression test:
                if (test.Test is BooleanLiteral literal)
                    return Infer(literal.Value ? test.Consequent : test.Alternate, depth + 1, returned);
                return ReturnValue.Choice(node, Infer(test.Consequent, depth + 1, returned),
                    Infer(test.Alternate, depth + 1, returned));
            case ArrayExpression array:
                var entries = new List<ReturnValue>();
                foreach (var item in array.Elements)
                {
                    if (entries.Count == 200) { incomplete = true; break; }
                    entries.Add(item == null ? new(node, "unknown") : Next(item));
                }
                return new(node, "array") { Items = entries };
            case ObjectExpression obj:
                var fields = new Dictionary<string, ReturnValue>(StringComparer.Ordinal);
                bool open = false;
                foreach (var entry in obj.Properties)
                {
                    if (--budget < 0 || fields.Count == 200) return new(node, "object") { Open = true };
                    if (entry is SpreadElement spread &&
                        Next(spread.Argument) is { Type: "object", Fields: { } extra, Open: false })
                    {
                        foreach (var pair in extra) fields[pair.Key] = pair.Value;
                        if (fields.Count > 200) return new(node, "object") { Open = true };
                        continue;
                    }
                    if (entry is not Property { Computed: false, Method: false } property ||
                        Key(property.Key) is not { } key || key is "__proto__" || key.Length > 512)
                    {
                        // Later assignments remain informative, but earlier values can be overwritten.
                        fields.Clear();
                        open = true;
                        continue;
                    }
                    fields[key] = Next(property.Value);
                }
                return new(node, "object") { Fields = fields, Open = open };
            case UnaryExpression unary:
                return new(node, unary.Operator switch
                {
                    Operator.LogicalNot => "boolean", Operator.TypeOf => "string",
                    Operator.UnaryNegation or Operator.UnaryPlus or Operator.BitwiseNot => "number", _ => "unknown"
                });
            case BinaryExpression binary:
                return Binary(binary, depth);
            case CallExpression call:
                return Call(call, depth, returned);
            case ChainExpression chain:
                return Next(chain.Expression);
            case MemberExpression member:
                // Prefer the host's precise path to materializing the entire vocabulary.
                if (member.Property is not Identifier { Name: "length" } &&
                    bindings.Value(member) is { Local: null } path)
                    return Resolve(member, path, depth);
                var parent = Next(member.Object);
                return member.Property switch
                {
                    Identifier id when !member.Computed => parent.Read(member, id.Name, ref budget),
                    StringLiteral key when member.Computed => parent.Read(member, key.Value, ref budget),
                    NumericLiteral index when index.Value >= 0 && double.IsInteger(index.Value) =>
                        parent.Element(member) with { Site = member, Optional = true },
                    _ => new(member, "unknown")
                };
        }

        return bindings.Value(node) is { } binding ? Resolve(node, binding, depth) : new(node, "unknown");
    }

    private ReturnValue Resolve(Node node, ScriptBindings.Binding binding, int depth)
    {
        if (binding.Helper != null) return new(node, "unknown");
        if (binding.Local == null) return Declared(node, binding.Result, binding.Member, depth);
        var value = binding.Local;
        if (binding.Member.Length == 0) return value with { Site = node };
        foreach (var name in binding.Member.Split('.'))
        {
            int first = name.IndexOf('[');
            if (first != 0) value = value.Read(node, first < 0 ? name : name[..first], ref budget);
            for (int i = first; i >= 0 && i < name.Length; i += 2)
                value = value.Element(node) with { Optional = true };
        }
        return value with { Site = node };
    }

    private static string? Key(Node key) => key switch
    {
        Identifier id => id.Name, StringLiteral literal => literal.Value, _ => null
    };

    private ReturnValue Call(CallExpression call, int depth, bool returned)
    {
        if (call.Callee is Identifier id && bindings.Helper(id) is { } helper)
        {
            if (call.Arguments.Count > 8 || call.Arguments.Any(a => a is SpreadElement)) return new(call, "unknown");
            var args = call.Arguments.Select(a => Infer(a, depth + 1)).ToArray();
            var results = Invoke(call, helper, args, depth + 1, inline: false);
            return results switch
            {
                [var single] => single with { Site = call },
                { Count: > 1 } => new(call, "anyOf") { Items = results },
                _ => new(call, "unknown")
            };
        }
        if (bindings.Resolve(call) is { } fn)
            return returned || !fn.IsAsync ? Declared(call, fn, "", depth) : new(call, "unknown");

        bool Builtin(string name) => !bindings.Declared(name) && !context.HasRoot(name);
        if (call.Callee is Identifier global && Builtin(global.Name))
        {
            if (global.Name == "String") return new(call, "string");
            if (global.Name == "Boolean") return new(call, "boolean");
            if (global.Name is "Number" or "parseInt" or "parseFloat") return new(call, "number");
        }
        if (call.Callee is not MemberExpression { Computed: false, Property: Identifier method } receiver)
            return new(call, "unknown");
        if (receiver.Object is Identifier { Name: "Array" } && method.Name == "isArray" && Builtin("Array"))
            return new(call, "boolean");
        if (receiver.Object is NewExpression { Callee: Identifier { Name: "Date" } } &&
            method.Name == "toISOString" && Builtin("Date")) return new(call, "string");

        var source = Infer(receiver.Object, depth + 1);
        if (source.Type == "string")
        {
            if (method.Name == "split") return new(call, "array") { Items = [new(call, "string")] };
            if (method.Name is "includes" or "startsWith" or "endsWith") return new(call, "boolean");
            if (method.Name is "toUpperCase" or "toLowerCase" or "trim" or "slice" or "substring")
                return new(call, "string");
        }
        if (source.Type != "array") return new(call, "unknown");
        if (method.Name is "filter" or "find" or "some" or "every" && (call.Arguments.Count == 0 ||
            call.Arguments[0] switch
            {
                Identifier { Name: "Boolean" } => !Builtin("Boolean"),
                IFunction { Async: false, Generator: false } predicate => HasEffects(predicate.Body, rejectCalls: true),
                _ => true
            }))
        {
            Invalidate();
            return new(call, "unknown");
        }
        return method.Name switch
        {
            "slice" or "filter" => source with { Site = call },
            "some" or "every" or "includes" => new(call, "boolean"),
            "join" => new(call, "string"),
            "find" or "at" => source.Element(call) with { Optional = true, Site = call },
            "map" when call.Arguments.Count > 0 => Project(call, source, depth + 1),
            _ => new(call, "unknown")
        };
    }

    private ReturnValue Project(CallExpression call, ReturnValue source, int depth)
    {
        var arg = call.Arguments[0];
        var callback = arg is Identifier name ? bindings.Helper(name) : arg as IFunction;
        if (callback == null || callback.Params.Count > 3) return new(call, "unknown");
        var items = Invoke(call, callback, [source.Element(call), new(call, "number"), source],
            depth, inline: arg is IFunction);
        return items == null ? new(call, "unknown") : new(call, "array") { Items = items };
    }

    private static bool PlainParameter(Node param) => param is Identifier ||
        param is ObjectPattern obj && obj.Properties.All(p => p is Property
            { Computed: false, Key: Identifier, Value: Identifier });

    private List<ReturnValue>? Invoke(Node site, IFunction callback, ReturnValue[] args, int depth, bool inline)
    {
        if (callbackDepth >= 6 || callback.Async || callback.Generator || callback.Params.Count > args.Length ||
            !callback.Params.All(PlainParameter)) return null;
        if (HasEffects(callback.Body, rejectCalls: false))
        {
            Invalidate();
            return null;
        }
        if (bindings.Fork(ref budget) is not { } local) return null;
        // An inline projection sees this exact scope. A named helper may have
        // closed over a different one. Keep the shadowed names, not their values.
        if (!inline) local.InvalidateLocals();
        var outer = bindings;
        var enclosingReturns = values;
        callbackDepth++;
        bindings = local;
        bindings.Delimiter('{');
        values = [];
        for (int i = 0; i < callback.Params.Count; i++) bindings.Declare(callback.Params[i], args[i]);
        if (callback.Body is Expression expression)
            values.Add(Infer(expression, depth));
        else if (callback.Body is not BlockStatement block || !Statements(block.Body, depth))
            values.Add(new(site, "unknown"));
        var items = values;
        values = enclosingReturns;
        bindings = outer;
        callbackDepth--;
        return items;
    }

    private ReturnValue Binary(BinaryExpression expr, int depth)
    {
        var op = expr.Operator;
        if (op is Operator.Equality or Operator.Inequality or Operator.StrictEquality or Operator.StrictInequality or
            Operator.LessThan or Operator.GreaterThan or Operator.LessThanOrEqual or Operator.GreaterThanOrEqual or Operator.In or Operator.InstanceOf)
            return new(expr, "boolean");
        var left = Infer(expr.Left, depth + 1);
        var right = Infer(expr.Right, depth + 1);
        if (op == Operator.LogicalAnd) return left.And(expr, right);
        if (op is Operator.LogicalOr or Operator.NullishCoalescing)
            return left.Fallback(expr, right, includeFalsy: op == Operator.LogicalOr);
        if (op == Operator.Addition && (left.Type == "string" || right.Type == "string")) return new(expr, "string");
        if (op is Operator.Addition or Operator.Subtraction or Operator.Multiplication or Operator.Division or Operator.Remainder or Operator.Exponentiation &&
            left.Type is "number" or "integer" && right.Type is "number" or "integer") return new(expr, "number");
        return new(expr, "unknown");
    }

    private ReturnValue Declared(Node site, JavaScriptFunction? function, string path, int depth)
    {
        token.ThrowIfCancellationRequested();
        if (--budget < 0 || depth > 12) return new(site, "unknown");
        IEnumerable<JavaScriptMember> Members(string parent) => function == null ? context.Children(parent)
            : function.Results.Where(m => m.Parent == parent);
        var parent = path[..Math.Max(0, path.LastIndexOf('.'))];
        var member = path.Length == 0 ? null : Members(parent).FirstOrDefault(m => m.Path == path && m.Key == null);
        if (member == null && path.EndsWith(".length", StringComparison.Ordinal) &&
            Declared(site, function, parent, depth + 1).Type is "array" or "string")
            return new(site, "number");
        string? type = member?.Type ?? (path.Length == 0 ? function?.ReturnType : null);
        if (type != null && type.Contains('|'))
        {
            var kinds = type.Split('|', StringSplitOptions.TrimEntries);
            if (kinds.Length <= 8 && kinds.All(k => k is "number" or "string" or "integer" or "boolean" or "null" or "array"))
                return new(site, "anyOf") { Items = [.. kinds.Select(k => k == "array"
                    ? ArrayValue() : new ReturnValue(site, k))], Open = true, Optional = member is { Required: false } };
            return new(site, "unknown");
        }
        if (type is "number" or "string" or "boolean" or "integer" or "null")
            return new(site, type) { Optional = member is { Required: false } };
        ReturnValue ArrayValue() => new(site, "array") { Items = [Declared(site, function, path + "[]", depth + 1)],
            Optional = member is { Required: false } };
        if (type == "array") return ArrayValue();
        if (type is "unknown" or "function" or "Promise") return new(site, "unknown");
        var children = Members(path).Where(m => !m.Name.EndsWith(']')).Take(201).ToArray();
        if (children.Length is 0 or > 200) return new(site, "unknown");
        var fields = new Dictionary<string, ReturnValue>(StringComparer.Ordinal);
        foreach (var child in children)
        {
            if (budget < 0) break;
            if (child.Key != null) return new(site, "unknown");
            if (fields.ContainsKey(child.Name)) continue;
            var nested = Declared(site, function, child.Path, depth + 1);
            fields[child.Name] = nested with { Optional = !child.Required };
        }
        return new(site, "object") { Fields = fields, Open = member?.AdditionalProperties == true };
    }
}
