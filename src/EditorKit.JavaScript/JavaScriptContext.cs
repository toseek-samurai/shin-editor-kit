using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.JavaScript;

/// <summary>A proposed JSON Schema, never a value produced by running the script.
/// Incomplete means some paths could not be described reliably.</summary>
public sealed record JavaScriptOutput(JsonElement Schema, bool Incomplete)
{
    /// <summary>Distinct calls to declared host functions. Not a runtime trace or a permission grant.</summary>
    public ImmutableArray<string> CallPaths { get; init; } = [];

    /// <summary>Why the proposal is incomplete. Does not contain source text or runtime values.</summary>
    public InferenceGap Gaps { get; init; }
}

/// <summary>Limits of static JSON shape inference.</summary>
[Flags]
public enum InferenceGap
{
    /// <summary>No known gap.</summary>
    None = 0,
    /// <summary>No value on a path or unsupported control flow.</summary>
    ControlFlow = 1,
    /// <summary>No declared shape for the referenced name.</summary>
    Member = 2,
    /// <summary>Unknown function result.</summary>
    Call = 4,
    /// <summary>Computed keys or spreads may add fields.</summary>
    DynamicObject = 8,
    /// <summary>No representative array element.</summary>
    EmptyArray = 16,
    /// <summary>Other expressions without a known JSON type.</summary>
    Expression = 32,
    /// <summary>Type analysis stopped at a bound.</summary>
    Limit = 64,
    /// <summary>A semantic provider could not represent the whole result as JSON Schema.</summary>
    UnresolvedType = 128
}

/// <summary>Optional static return inference on a function-body language analyzer.</summary>
public interface IJavaScriptAnalyzer : ILanguageAnalyzer
{
    /// <summary>Return null for invalid syntax or an exceeded analysis limit. Run off the UI thread.</summary>
    JavaScriptOutput? InferOutput(TextSnapshot snapshot, CancellationToken cancellationToken);
}

/// <summary>A named value in a host-provided object graph. Use dot paths and [] for array items.</summary>
public sealed record JavaScriptMember(string Path, string Type, string? Description = null)
{
    /// <summary>Literal key on Path, rather than part of the path. Uses escaped bracket access.</summary>
    public string? Key { get; init; }
    /// <summary>Required when supplied as an object argument property.</summary>
    public bool Required { get; init; }
    /// <summary>Whether a declared record also admits arbitrary keys.
    /// Null means the host did not supply an object policy.</summary>
    public bool? AdditionalProperties { get; init; }

    /// <summary>Optional simple type name from the host's trusted ambient declarations.
    /// Use for generic or overloaded TypeScript members. Raw type expressions are not accepted.</summary>
    public string? AmbientType { get; init; }

    internal string Name => Key ?? Path[(Path.LastIndexOf('.') + 1)..];
    internal string Parent => Key != null ? Path : Path[..Math.Max(0, Path.LastIndexOf('.'))];
}

/// <summary>A positional parameter, optionally with the shape of an object argument.
/// InitialValue is trusted example source to select on insertion, not an execution value.</summary>
public sealed record JavaScriptParameter(string Name, ImmutableArray<JavaScriptMember> Fields,
    bool Optional = false, string? InitialValue = null)
{
    /// <summary>Optional named schema in TypeScriptBodyOptions.Schemas for the complete argument.
    /// Fields remain available to JavaScript and to hosts without a matching schema.</summary>
    public string? SchemaType { get; init; }

    internal string Display
    {
        get
        {
            if (Optional || Fields.IsEmpty) return Name + (Optional ? "?" : "");
            var keys = Fields.Where(f => f.Parent.Length == 0).Take(8)
                .Select(f => f.Name + (f.Required ? ": " : "?: ") + f.Type);
            return "{ " + string.Join(", ", keys) + " }";
        }
    }
}

/// <summary>A statically addressable host function. Results describe the resolved value for async calls.</summary>
public sealed record JavaScriptFunction(string Path, string ReturnType,
    ImmutableArray<JavaScriptParameter> Parameters, ImmutableArray<JavaScriptMember> Results, bool IsAsync = false)
{
    /// <summary>A synchronous host observer that cannot modify its arguments or
    /// reenter script code. Only standalone calls with simple reads qualify.</summary>
    public bool PreservesBindings { get; init; }

    internal string Name => Path[(Path.LastIndexOf('.') + 1)..];
    internal string Arguments => string.Join(", ", Parameters.TakeWhile(p => !p.Optional).Select(p => p.InitialValue ?? p.Name));

    /// <summary>A complete expression for a host's insert-call command. Does not evaluate the call.</summary>
    public string Invocation => (IsAsync ? "await " : "") + Path + "(" + Arguments + ")";

    internal SignatureHelp Signature(int active)
    {
        var parts = Parameters.Select(p => p.Display).ToArray();
        var label = $"{Name}({string.Join(", ", parts)}) : {ReturnType}";
        var start = Name.Length + 1;
        for (int i = 0; i < active && i < parts.Length; i++) start += parts[i].Length + 2;
        return new(label, active < parts.Length ? new(start, parts[active].Length) : null);
    }
}

/// <summary>Immutable vocabulary for an editor session. Reuse a shared base and overlay
/// document-local symbols or more precise function contracts by exact path.</summary>
public sealed class JavaScriptContext
{
    /// <summary>Optional JSON Schema for advisory return checks, detached on assignment.
    /// The host owns full validation. Null means no JSON return contract.</summary>
    public JsonElement? OutputSchema { get; init => field = value?.Clone(); }

    /// <summary>Inspect direct static accesses to host records. Only records explicitly marked
    /// AdditionalProperties=false are complete enough for unknown-member diagnostics.</summary>
    public bool CheckHostReferences { get; init; }

    private readonly JavaScriptContext? parent;
    private readonly FrozenDictionary<string, JavaScriptFunction> functions;
    private readonly FrozenDictionary<string, JavaScriptMember[]> members;

    /// <summary>Snapshot the declarations. Function paths must be distinct in each layer.</summary>
    public JavaScriptContext(IEnumerable<JavaScriptMember> members,
        IEnumerable<JavaScriptFunction>? functions = null, JavaScriptContext? parent = null)
    {
        this.parent = parent;
        this.functions = (functions ?? []).ToFrozenDictionary(f => f.Path, StringComparer.Ordinal);
        var paths = new Dictionary<string, JavaScriptMember>(StringComparer.Ordinal);
        var keys = new List<JavaScriptMember>();
        foreach (var field in members)
        {
            if (field.Key != null) keys.Add(field);
            else paths[field.Path] = field;
        }
        foreach (var fn in this.functions.Values)
        {
            if (!IsPath(fn.Path) || fn.Results.IsDefault || fn.Parameters.IsDefault ||
                fn.Parameters.Any(p => p.Fields.IsDefault))
                throw new ArgumentException("Provide static paths and initialized function shapes.", nameof(functions));
            paths[fn.Path] = new(fn.Path, fn.IsAsync ? "Promise" : "function");
        }
        foreach (var path in paths.Keys.ToArray())
        {
            var prefix = path;
            while (prefix.LastIndexOf('.') is > 0 and var dot)
            {
                prefix = prefix[..dot];
                if (!paths.TryAdd(prefix, new(prefix, "namespace"))) break;
            }
        }
        this.members = paths.Values.OrderBy(m => m.Name, StringComparer.Ordinal).Concat(keys)
            .GroupBy(m => m.Parent, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
    }

    /// <summary>Whether a name can be used as a plain member in this provider's static paths.</summary>
    public static bool IsIdentifier(string name) => name.Length > 0 && !char.IsDigit(name[0]) && name.All(IsPart);

    /// <summary>Accept only bounded dotted static paths, not expressions.</summary>
    public static bool IsPath(string path) => path.Length <= 1024 && path.Split('.').All(IsIdentifier);
    internal static bool IsPart(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';

    internal IEnumerable<JavaScriptMember> Children(string path)
    {
        for (var layer = this; layer != null; layer = layer.parent)
            if (layer.members.TryGetValue(path, out var list))
                foreach (var member in list) yield return member;
    }

    internal bool HasRoot(string name) => Children("").Any(m => m.Name == name);

    internal IEnumerable<JavaScriptMember> DeclaredMembers()
    {
        var seen = new HashSet<(string, string?)>();
        for (var layer = this; layer != null; layer = layer.parent)
            foreach (var member in layer.members.Values.SelectMany(m => m))
                if (member.Type != "namespace" && !layer.functions.ContainsKey(member.Path) &&
                    seen.Add((member.Path, member.Key))) yield return member;
    }

    internal IEnumerable<JavaScriptFunction> DeclaredFunctions()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var layer = this; layer != null; layer = layer.parent)
            foreach (var fn in layer.functions.Values)
                if (seen.Add(fn.Path)) yield return fn;
    }

    internal JavaScriptFunction? Function(string path)
    {
        for (var layer = this; layer != null; layer = layer.parent)
            if (layer.functions.TryGetValue(path, out var fn)) return fn;
        return null;
    }

    /// <summary>Find a declared function under the caret in a function body. Ignore data,
    /// comments, dynamic calls and calls absent from this vocabulary.</summary>
    public JavaScriptFunction? CallAt(TextSnapshot snapshot, int offset, CancellationToken cancellationToken = default) =>
        ScriptBindings.At(this, snapshot, offset, cancellationToken);
}
