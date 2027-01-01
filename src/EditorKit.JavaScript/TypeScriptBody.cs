using System.Collections.Immutable;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.JavaScript;

/// <summary>Types available inside an async script body.</summary>
public sealed record TypeScriptBodyOptions
{
    /// <summary>JSON Schema shapes by simple or namespace-qualified name. Refer to a named
    /// type in a JavaScriptMember.Type, or use a local #/$defs/Name reference in another shape.
    /// CreateFunctionBody captures the shapes before returning; the host can then dispose their documents.</summary>
    public IReadOnlyDictionary<string, JsonElement> Schemas { get; init; } = new Dictionary<string, JsonElement>();

    /// <summary>Optional name from Schemas to check return statements against. Does not constrain inference.</summary>
    public string? OutputType { get; init; }

    /// <summary>Permit an implicit return alongside a declared output type.</summary>
    public bool AllowImplicitReturn { get; init; }

    /// <summary>Report imports, ambient declarations, decorators, enums and suppressed diagnostics.
    /// Advisory only. A host must enforce its own execution policy independently.</summary>
    public bool Restricted { get; init; }

    /// <summary>Optional, host-defined static diagnostics. Not an execution sandbox.</summary>
    public TypeScriptHostRules? HostRules { get; init; }
}

/// <summary>Advisory checks on value expressions in an embedded script. Names are case sensitive.</summary>
public sealed record TypeScriptHostRules
{
    /// <summary>Unavailable value identifiers, including local bindings but not type or property names.</summary>
    public ImmutableArray<string> ReservedIdentifiers { get; init; } = [];
    /// <summary>Unavailable properties on any object, including literal bracket access.</summary>
    public ImmutableArray<string> ForbiddenProperties { get; init; } = [];
    /// <summary>Unavailable properties of unshadowed globals, for example Object.defineProperty.</summary>
    public ImmutableArray<string> ForbiddenPaths { get; init; } = [];
    /// <summary>Each listed global root may only be used in the listed direct calls.
    /// An asterisk matches one identifier segment. Local bindings are not host objects.</summary>
    public ImmutableArray<TypeScriptCallRule> DirectCalls { get; init; } = [];
}

/// <summary>Constraints on a static host function, such as bus.send or api.*.read.</summary>
public sealed record TypeScriptCallRule(string Path)
{
    /// <summary>Require an immediate await expression.</summary>
    public bool RequireAwait { get; init; }
    /// <summary>Require this exact arity without spreads.</summary>
    public int? ArgumentCount { get; init; }
    /// <summary>Require a string literal as the first argument.</summary>
    public bool LiteralFirstArgument { get; init; }
    /// <summary>Optional limit on distinct literal names in the same body.</summary>
    public int? DistinctNameLimit { get; init; }
}

/// <summary>Static call to an unshadowed function from the host vocabulary.</summary>
public readonly record struct TypeScriptCall(TextSpan Span, JavaScriptFunction Function);

/// <summary>Host operations on the TypeScript function body returned in EditorLanguage.Analyzer.</summary>
public sealed class TypeScriptBody : ILanguageAnalyzer, ICompletionProvider, ISignatureHelpProvider, ISymbolNavigationProvider, ITypeScriptHints
{
    private readonly TypeScriptLanguageService service;
    private readonly JavaScriptContext context;
    private readonly TypeScriptBodyOptions options;
    private readonly object binding = new();
    private static readonly JsonSerializerOptions WireOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    internal TypeScriptBody(TypeScriptLanguageService service, JavaScriptContext context, TypeScriptBodyOptions options)
    {
        this.service = service;
        this.context = context;
        // Requests may run long after the caller has disposed the owning JsonDocument.
        var schemas = options.Schemas.ToDictionary(p => p.Key, p => p.Value.Clone(), StringComparer.Ordinal);
        if (options.OutputType != null && !schemas.ContainsKey(options.OutputType))
            throw new ArgumentException("Unknown output type.", nameof(options));
        this.options = options with { Schemas = schemas };
    }

    Task<JsonElement> ITypeScriptHints.HintsAsync(TextSnapshot source, CancellationToken token) =>
        Request("hints", source, 0, token);

    Task<JsonElement> ITypeScriptHints.SymbolsAsync(TextSnapshot source, CancellationToken token) =>
        Request("symbols", source, 0, token);

    Task<JsonElement> ITypeScriptHints.DocumentationAsync(TextSnapshot source, int offset, CancellationToken token) =>
        Request("documentation", source, offset, token);

    internal Task<JsonElement> Request(string op, TextSnapshot source, int offset, CancellationToken token,
        string? newName = null, int? length = null)
    {
        token.ThrowIfCancellationRequested();
        if ((uint)offset > source.Length || source.Length > FunctionBodyLanguage.MaxLength)
            return Task.FromResult(default(JsonElement));
        // The syntax walk checks local shadowing. Calls() resolves the names against
        // this exact host in managed code; no declarations are needed for that walk.
        if (op == "calls")
            return service.SendAsync(null, _ => JsonSerializer.SerializeToUtf8Bytes(new { op, source = source.GetText() }), token);
        return service.SendAsync(binding, include => JsonSerializer.SerializeToUtf8Bytes(new
        {
            op, source = source.GetText(), offset, newName, length,
            host = include ? HostDeclarations() : null
        }, WireOptions), token);
    }

    private readonly record struct Field(string Path, string? Key, string Type, bool Required,
        bool? AdditionalProperties, string? AmbientType)
    {
        internal Field(JavaScriptMember m) : this(m.Path, m.Key, m.Type, m.Required, m.AdditionalProperties, m.AmbientType) { }
    }

    private object HostDeclarations()
    {
        // Large catalogs repeat the same option and result fields thousands of times.
        // Intern only the wire representation, never hover text or host objects.
        var fields = new List<Field>();
        var ids = new Dictionary<Field, int>();
        int Id(JavaScriptMember member)
        {
            var field = new Field(member);
            if (ids.TryGetValue(field, out var id)) return id;
            id = fields.Count;
            ids.Add(field, id);
            fields.Add(field);
            return id;
        }
        var functions = context.DeclaredFunctions().Select(f => new
        {
            f.Path, f.ReturnType, f.IsAsync, results = f.Results.Select(Id).ToArray(),
            parameters = f.Parameters.Select(p => new { optional = p.Optional, schemaType = p.SchemaType,
                fields = p.Fields.Select(Id).ToArray() }).ToArray()
        }).ToArray();
        return new
        {
            options = new { schemas = options.Schemas, output = options.OutputType,
                allowVoid = options.AllowImplicitReturn, restricted = options.Restricted, rules = options.HostRules },
            members = context.DeclaredMembers().Select(m => new Field(m)),
            fields, functions
        };
    }

    private static TextSpan Span(JsonElement item, int at = 0) => new(item[at].GetInt32(), item[at+1].GetInt32());

    /// <inheritdoc/>
    public async ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken token)
    {
        var result = await Request("analyze", snapshot, 0, token).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object)
            return new() { HasDiagnosticReport = false, Diagnostics = [new(default, snapshot.Length > FunctionBodyLanguage.MaxLength
                ? "TypeScript analysis size limit reached." : "TypeScript analysis unavailable.",
                DiagnosticSeverity.Information) { Code = "ts.unavailable" }] };
        return new()
        {
            Tokens = [.. result.GetProperty("tokens").EnumerateArray().Select(t =>
                new SyntaxToken(Span(t), (TokenKind)t[2].GetInt32(), t[3].GetString()))],
            Diagnostics = [.. result.GetProperty("diagnostics").EnumerateArray().Select(d =>
                new Diagnostic(Span(d), d[3].GetString()!)
                {
                    Code = d[2].ValueKind == JsonValueKind.String ? d[2].GetString() : "TS" + d[2].GetInt32()
                })],
            Folds = [.. result.GetProperty("folds").EnumerateArray().Select(f => Span(f))
                .Select(s => new FoldRange(snapshot.GetPoint(s.Start).Line, snapshot.GetPoint(s.End).Line))
                .Where(f => f.LastLine > f.FirstLine + 1).OrderBy(f => f.FirstLine)]
        };
    }

    /// <inheritdoc/>
    public bool IsTrigger(char typed) => typed is '.' or '{' || JavaScriptContext.IsPart(typed);

    /// <inheritdoc/>
    public async ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
    {
        var result = await Request("completion", request.Snapshot, request.Offset, token).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Array) return [];
        return [.. result.EnumerateArray().Select(i =>
            new CompletionItem(i[0].GetString()!, Span(i, 2), i[4].GetString()!, i[1].GetString()))];
    }

    /// <inheritdoc/>
    public async ValueTask<SignatureHelp?> GetSignatureAsync(TextSnapshot snapshot, int offset, CancellationToken token)
    {
        var result = await Request("signature", snapshot, offset, token).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Array
            ? new(result[0].GetString()!, Span(result,1) is { Length: > 0 } active ? active : null) : null;
    }

    /// <inheritdoc/>
    public async ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, CancellationToken token)
    {
        var result = await Request("navigation", snapshot, offset, token).ConfigureAwait(false);
        return result.ValueKind == JsonValueKind.Array
            ? new(Span(result[0]), [.. result[1].EnumerateArray().Select(i => Span(i))]) : null;
    }

    private ImmutableArray<TypeScriptCall> Calls(JsonElement calls)
    {
        if (calls.ValueKind != JsonValueKind.Array) return [];
        var list = ImmutableArray.CreateBuilder<TypeScriptCall>();
        foreach (var item in calls.EnumerateArray())
            if (context.Function(item[2].GetString()!) is { } fn) list.Add(new(Span(item), fn));
        return list.ToImmutable();
    }

    /// <summary>Find references to host calls, ignoring shadowed roots and literal text.</summary>
    public async Task<ImmutableArray<TypeScriptCall>> CallsAsync(TextSnapshot source, CancellationToken token) =>
        Calls(await Request("calls", source, 0, token).ConfigureAwait(false));

    /// <summary>Infer the awaited result without imposing the declared return type.</summary>
    public async Task<JavaScriptOutput?> InferAsync(TextSnapshot source, CancellationToken token)
    {
        var result = await Request("infer", source, 0, token).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object) return null;
        bool partial = result.GetProperty("incomplete").GetBoolean();
        return new(result.GetProperty("schema"), partial)
        {
            Gaps = partial ? InferenceGap.UnresolvedType : InferenceGap.None,
            CallPaths = [.. Calls(result.GetProperty("calls")).Select(c => c.Function.Path).Distinct()]
        };
    }
}
