using System.Collections.Immutable;
using System.Text.Json;
using EditorKit.Core;
using Buffer = EditorKit.Lsp.LspSession.Buffer;

namespace EditorKit.Lsp;

internal sealed class LspLanguage(LspSession session, Buffer file, string[] legend, bool definition, bool references, bool folding) :
    ILanguageAnalyzer, IVersionedDiagnostics, ICompletionProvider, ISignatureHelpProvider, ISymbolNavigationProvider, IRenameProvider, ICodeActionProvider
{
    private sealed record Report(TextSnapshot Basis, long Revision, ImmutableArray<Diagnostic> Items);
    private volatile Report? latest;
    public event Action<TextSnapshot>? DiagnosticsChanged;

    public ImmutableArray<Diagnostic> GetDiagnostics(TextSnapshot snapshot) =>
        latest is { } report && report.Basis == snapshot && report.Revision == session.Revision &&
        session.IsSynchronized ? report.Items : default;

    internal void Publish(TextSnapshot snapshot, JsonElement incoming)
    {
        long revision = session.Revision;
        if (incoming.ValueKind != JsonValueKind.Array) return;
        var items = ImmutableArray.CreateBuilder<Diagnostic>();
        foreach (var item in incoming.EnumerateArray().Take(200))
        {
            if (item.String("message") is not { Length: > 0 } message ||
                !item.TryGetProperty("range", out var r) || LspResults.Range(snapshot, r) is not { } span) return;
            var severity = item.TryGetProperty("severity", out var s) && s.ValueKind == JsonValueKind.Number &&
                s.TryGetInt32(out var number) ? number : 1;
            var kind = severity switch { 1 => DiagnosticSeverity.Error, 2 => DiagnosticSeverity.Warning,
                _ => DiagnosticSeverity.Information };
            items.Add(new(span, message[..Math.Min(1024, message.Length)], kind)
                { Code = item.String("code") is { Length: <= 128 } code ? code : null });
        }
        if (file.File.Document.Snapshot != snapshot) return;
        latest = new(snapshot, revision, [.. items.OrderBy(i => i.Span.Start)]);
        DiagnosticsChanged?.Invoke(snapshot);
    }

    public static EditorLanguage Create(LspSession session, Buffer file, JsonElement capabilities)
    {
        bool Supports(string key) => capabilities.TryGetProperty(key, out var value) &&
            value.ValueKind is JsonValueKind.True or JsonValueKind.Object;

        string[] legend = [];
        if (capabilities.TryGetProperty("semanticTokensProvider", out var semantic) &&
            semantic.ValueKind == JsonValueKind.Object && semantic.TryGetProperty("full", out var full) &&
            full.ValueKind is JsonValueKind.True or JsonValueKind.Object)
        {
            var types = semantic.GetProperty("legend").GetProperty("tokenTypes");
            if (types.GetArrayLength() is > 0 and <= 512)
                legend = [.. types.EnumerateArray().Select(t => t.GetString() ?? "")];
        }
        bool definition = Supports("definitionProvider"), references = Supports("referencesProvider");
        var provider = new LspLanguage(session, file, legend, definition, references, Supports("foldingRangeProvider"));
        return new(provider, Supports("completionProvider") ? provider : null)
        {
            Signatures = Supports("signatureHelpProvider") ? provider : null,
            Navigation = definition || references ? provider : null,
            CodeActions = session.EnableEditProposals && Supports("codeActionProvider") ? provider : null,
            Rename = Supports("renameProvider") ? provider : null
        };
    }

    private object Identifier => new { uri = file.Uri.AbsoluteUri };

    public ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken) =>
        session.QueryAsync(file, snapshot, new LanguageAnalysis { HasDiagnosticReport = false }, async (rpc, token) =>
        {
            ImmutableArray<SyntaxToken> tokens = [];
            if (legend.Length != 0)
            {
                var result = await rpc.RequestAsync("textDocument/semanticTokens/full", new { textDocument = Identifier }, token)
                    .ConfigureAwait(false);
                tokens = LspResults.Tokens(snapshot, result, legend, token);
            }
            ImmutableArray<FoldRange> folds = [];
            if (folding)
            {
                try
                {
                    var result = await rpc.RequestAsync("textDocument/foldingRange", new { textDocument = Identifier }, token)
                        .ConfigureAwait(false);
                    folds = LspResults.Folds(snapshot, result);
                }
                catch (StreamJsonRpc.RemoteInvocationException) { } // Keep tokens if the optional provider fails.
            }
            var issues = GetDiagnostics(snapshot);
            return new LanguageAnalysis { Tokens = tokens, Folds = folds, HasDiagnosticReport = !issues.IsDefault,
                Diagnostics = issues.IsDefault ? [] : issues };
        }, cancellationToken);

    public bool IsTrigger(char typed) => typed == '.';

    public ValueTask<ImmutableArray<CompletionItem>> CompleteAsync(CompletionRequest request, CancellationToken cancellationToken) =>
        session.QueryAsync(file, request.Snapshot, ImmutableArray<CompletionItem>.Empty, async (rpc, token) =>
        {
            var args = new { textDocument = Identifier, position = Buffer.Position(request.Snapshot.GetPoint(request.Offset)) };
            var result = await rpc.RequestAsync("textDocument/completion", args, token).ConfigureAwait(false);
            return LspResults.Completions(request, result, session.EnableEditProposals);
        }, cancellationToken);

    public ValueTask<ImmutableArray<QuickFix>> GetActionsAsync(TextSnapshot snapshot, TextSpan range, CancellationToken cancellationToken) =>
        session.QueryAsync(file, snapshot, ImmutableArray<QuickFix>.Empty, async (rpc, token) =>
        {
            if (!range.Fits(snapshot.Length)) return [];
            var result = await rpc.RequestAsync("textDocument/codeAction", new
            {
                textDocument = Identifier,
                range = new { start = Buffer.Position(snapshot.GetPoint(range.Start)), end = Buffer.Position(snapshot.GetPoint(range.End)) },
                context = new { diagnostics = Array.Empty<object>(), only = new[] { "quickfix" } }
            }, token).ConfigureAwait(false);
            return LspResults.Actions(snapshot, file.Uri, result);
        }, cancellationToken);

    public ValueTask<SignatureHelp?> GetSignatureAsync(TextSnapshot snapshot, int offset, CancellationToken cancellationToken) =>
        session.QueryAsync(file, snapshot, null, async (rpc, token) =>
        {
            var args = new { textDocument = Identifier, position = Buffer.Position(snapshot.GetPoint(offset)) };
            return LspResults.Signature(await rpc.RequestAsync("textDocument/signatureHelp", args, token).ConfigureAwait(false));
        }, cancellationToken);

    public ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, CancellationToken cancellationToken) =>
        GetTargetsAsync(snapshot, offset, SymbolQuery.All, cancellationToken);

    public ValueTask<SymbolTargets?> GetTargetsAsync(TextSnapshot snapshot, int offset, SymbolQuery query,
        CancellationToken cancellationToken) =>
        session.QueryAsync<SymbolTargets?>(file, snapshot, null, async (rpc, token) =>
        {
            var position = Buffer.Position(snapshot.GetPoint(offset));
            DocumentLocation? declaration = null;
            if (definition && query != SymbolQuery.References)
            {
                var result = await rpc.RequestAsync("textDocument/definition", new { textDocument = Identifier, position }, token)
                    .ConfigureAwait(false);
                if (result.ValueKind == JsonValueKind.Object) declaration = Location(result);
                else if (result.ValueKind == JsonValueKind.Array && result.GetArrayLength() == 1)
                    declaration = Location(result[0]);
            }
            var local = new List<TextSpan>();
            var other = ImmutableArray.CreateBuilder<DocumentLocation>();
            if (references && query != SymbolQuery.Definition)
            {
                var args = new { textDocument = Identifier, position, context = new { includeDeclaration = false } };
                var result = await rpc.RequestAsync("textDocument/references", args, token).ConfigureAwait(false);
                if (result.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in result.EnumerateArray().Take(4096))
                    {
                        token.ThrowIfCancellationRequested();
                        if (Location(item) is not { } location) continue;
                        if (location.Snapshot == snapshot) local.Add(location.Span);
                        else other.Add(location);
                    }
                }
            }
            bool here = declaration?.Snapshot == snapshot;
            return new(here ? declaration!.Span : null, [.. local.Distinct().OrderBy(s => s.Start)])
            {
                ExternalDefinition = here ? null : declaration, ExternalReferences = other.ToImmutable()
            };
        }, cancellationToken);

    private DocumentLocation? Location(JsonElement item)
    {
        bool link = item.String("targetUri") is not null;
        var target = session.Resolve(item.String(link ? "targetUri" : "uri"));
        if (target is null || !item.TryGetProperty(link ? "targetSelectionRange" : "range", out var range) ||
            LspResults.Range(target.Sent, range) is not { Length: > 0 } span) return null;
        return new(target.Uri, target.Sent, span);
    }

    public ValueTask<RenamePreview?> PreviewRenameAsync(TextSnapshot snapshot, int offset, string newName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(newName) || newName.Length > 256 || newName.Any(char.IsControl))
            return new((RenamePreview?)null);
        return session.QueryAsync(file, snapshot, null, async (rpc, token) =>
        {
            var args = new { textDocument = Identifier, position = Buffer.Position(snapshot.GetPoint(offset)), newName };
            var response = await rpc.RequestAsync("textDocument/rename", args, token).ConfigureAwait(false);
            return ReadPreview(response, offset, newName, token);
        }, cancellationToken);
    }

    // Reject the entire workspace edit instead of silently dropping an unknown
    // file, annotation, operation or unsupported replacement.
    private RenamePreview? ReadPreview(JsonElement result, int offset, string name, CancellationToken token)
    {
        if (result.ValueKind != JsonValueKind.Object || result.EnumerateObject().Count() != 1) return null;
        var documents = ImmutableArray.CreateBuilder<RenameDocument>();
        var seen = new HashSet<Buffer>();
        bool coversRequest = false;
        int remaining = 4096;
        if (result.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Object)
        {
            foreach (var pair in changes.EnumerateObject())
                if (!Add(session.Resolve(pair.Name), pair.Value)) return null;
        }
        else if (result.TryGetProperty("documentChanges", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var change in list.EnumerateArray())
            {
                if (change.ValueKind != JsonValueKind.Object || change.TryGetProperty("kind", out _) ||
                    !change.TryGetProperty("textDocument", out var id) || !change.TryGetProperty("edits", out var edits) ||
                    session.Resolve(id.String("uri")) is not { } target || !id.TryGetProperty("version", out var version) ||
                    version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) ||
                    v != target.Version || !Add(target, edits)) return null;
            }
        }
        return coversRequest ? new(documents.ToImmutable()) : null;

        bool Add(Buffer? target, JsonElement edits)
        {
            if (target is null || !seen.Add(target) || edits.ValueKind != JsonValueKind.Array ||
                edits.GetArrayLength() == 0 || (remaining -= edits.GetArrayLength()) < 0) return false;
            var basis = target.Sent;
            var replacements = new List<TextEdit>();
            foreach (var edit in edits.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (edit.String("newText") != name || edit.TryGetProperty("annotationId", out _) ||
                    !edit.TryGetProperty("range", out var range) ||
                    LspResults.Range(basis, range) is not { Length: > 0 } span) return false;
                var start = basis.GetPoint(span.Start);
                var end = basis.GetPoint(span.End);
                if (start.Line != end.Line) return false;
                if (target == file && offset >= span.Start && offset <= span.End) coversRequest = true;
                replacements.Add(new(start, end, name));
            }
            replacements.Sort((a, b) => a.Start.CompareTo(b.Start));
            for (int i = 1; i < replacements.Count; i++)
                if (replacements[i - 1].End.CompareTo(replacements[i].Start) > 0) return false;
            documents.Add(new(target.Uri, basis, [.. replacements]));
            return true;
        }
    }
}
