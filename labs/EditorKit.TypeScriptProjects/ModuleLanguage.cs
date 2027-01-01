using System.Collections.Immutable;
using System.Text.Json;
using EditorKit.Core;
using EditorKit.JavaScript;

namespace EditorKit.TypeScriptProjects;

internal sealed class ModuleLanguage(TypeScriptProject project, string path) :
    ILanguageAnalyzer, ICompletionProvider, ISymbolNavigationProvider, IRenameProvider, ISignatureHelpProvider,
    ITypeScriptHints, ICodeActionProvider
{
    public async ValueTask<ImmutableArray<QuickFix>> GetActionsAsync(TextSnapshot snapshot, TextSpan range, CancellationToken token)
    {
        var state = project.Current;
        if (!range.Fits(snapshot.Length) || !state.Files.TryGetValue(path, out var file) || file.Text != snapshot || file.ReadOnly)
            return [];
        var result = await project.Request(state, "actions", token, path, range.Start, length: range.Length).ConfigureAwait(false);
        return TypeScriptEdits.Actions(snapshot, result, token);
    }

    public Task<JsonElement> HintsAsync(TextSnapshot snapshot, CancellationToken token) =>
        Request(project.Current, snapshot, "hints", 0, token);

    public Task<JsonElement> SymbolsAsync(TextSnapshot snapshot, CancellationToken token) =>
        Request(project.Current, snapshot, "outline", 0, token);

    public Task<JsonElement> DocumentationAsync(TextSnapshot snapshot, int offset, CancellationToken token) =>
        Request(project.Current, snapshot, "documentation", offset, token);

    private Task<JsonElement> Request(TypeScriptProject.Revision revision, TextSnapshot text, string op,
        int at, CancellationToken token, string? name = null)
    {
        token.ThrowIfCancellationRequested();
        if (!revision.Files.TryGetValue(path, out var file) || file.Text != text || (uint)at > text.Length)
            return Task.FromResult(default(JsonElement));
        return project.Request(revision, op, token, path, at, name);
    }

    private static TextSpan Range(JsonElement row, int i = 0) => new(row[i].GetInt32(), row[i+1].GetInt32());

    public async ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken token)
    {
        var state = project.Current;
        if (!project.IsCatalog && state.Dependencies == null)
            await project.DependenciesAsync(token).ConfigureAwait(false);
        var result = await Request(state, snapshot, "analyze", 0, token).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object)
            return new() { HasDiagnosticReport = false, Diagnostics = [new(default,
                "TypeScript project analysis unavailable.", DiagnosticSeverity.Information) { Code = "ts.unavailable" }] };
        var errors = ImmutableArray.CreateBuilder<Diagnostic>();
        var notices = ImmutableArray.CreateBuilder<Diagnostic>();
        foreach (var row in result.GetProperty("diagnostics").EnumerateArray())
        {
            var span = Range(row);
            if (!span.Fits(snapshot.Length)) continue;
            bool notice = row[4].GetBoolean();
            (notice ? notices : errors).Add(new(span, row[3].GetString()!,
                notice ? DiagnosticSeverity.Information : DiagnosticSeverity.Error) { Code = "TS" + row[2].GetInt32() });
        }
        return new()
        {
            Tokens = [.. result.GetProperty("tokens").EnumerateArray().Where(r => Range(r).Fits(snapshot.Length))
                .Select(r => new SyntaxToken(Range(r), (TokenKind)r[2].GetInt32(), r[3].GetString()))],
            Diagnostics = errors.ToImmutable(),
            Notices = notices.ToImmutable()
        };
    }

    public bool IsTrigger(char typed) => typed == '.' || char.IsAsciiLetter(typed);
    public async ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken token)
    {
        var result = await Request(project.Current, request.Snapshot, "completion", request.Offset, token).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Array) return [];
        return [.. result.EnumerateArray().Where(r => Range(r, 1).Fits(request.Snapshot.Length))
            .Select(r => new CompletionItem(r[0].GetString()!, Range(r, 1), r[0].GetString()!, r[3].GetString()))];
    }

    public async ValueTask<SignatureHelp?> GetSignatureAsync(TextSnapshot snapshot, int offset, CancellationToken token)
    {
        var result = await Request(project.Current, snapshot, "signature", offset, token).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Array) return null;
        return new(result[0].GetString()!, Range(result, 1) is { Length: > 0 } p ? p : null);
    }

    private static DocumentLocation? Location(TypeScriptProject.Revision state, JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Array || !state.Files.TryGetValue(row[0].GetString()!, out var target)) return null;
        var span = Range(row, 1);
        return span.Fits(target.Text.Length) ? new(target.Uri, target.Text, span) : null;
    }

    public ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, CancellationToken token) =>
        GetTargetsAsync(snapshot, offset, SymbolQuery.All, token);

    public async ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, SymbolQuery query, CancellationToken token)
    {
        var state = project.Current;
        var operation = query switch
        {
            SymbolQuery.Definition => "definition",
            SymbolQuery.References => "references",
            _ => "navigate"
        };
        var result = await Request(state, snapshot, operation, offset, token).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Object) return null;
        var def = Location(state, result.GetProperty("definition"));
        var refs = result.GetProperty("references").EnumerateArray().Select(r => Location(state, r)).OfType<DocumentLocation>();
        return new(def?.Snapshot == snapshot ? def.Span : null, [.. refs.Where(r => r.Snapshot == snapshot).Select(r => r.Span)])
        {
            ExternalDefinition = def?.Snapshot == snapshot ? null : def,
            ExternalReferences = [.. refs.Where(r => r.Snapshot != snapshot)]
        };
    }

    public async ValueTask<RenamePreview?> PreviewRenameAsync(TextSnapshot snapshot, int offset, string newName,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(newName) || newName.Length > 128) return null;
        var state = project.Current;
        var result = await Request(state, snapshot, "rename", offset, token, newName).ConfigureAwait(false);
        if (result.ValueKind != JsonValueKind.Array) return null;
        var edits = new List<(DocumentLocation Target, string Name)>();
        foreach (var row in result.EnumerateArray())
        {
            if (Location(state, row) is not { } target || state.Files[row[0].GetString()!].ReadOnly) return null;
            edits.Add((target, row[3].GetString()!));
        }
        if (edits.Count == 0 || state != project.Current) return null;
        return project.Track(new([.. edits.GroupBy(e => e.Target.Uri).Select(group => new RenameDocument(group.Key,
            group.First().Target.Snapshot, [.. group.OrderBy(e => e.Target.Span.Start).Select(e => new TextEdit(
                e.Target.Snapshot.GetPoint(e.Target.Span.Start), e.Target.Snapshot.GetPoint(e.Target.Span.End), e.Name))]))]), state);
    }
}
