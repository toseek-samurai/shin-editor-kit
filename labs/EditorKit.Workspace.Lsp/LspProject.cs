using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using EditorKit.Core;
using EditorKit.Lsp;

namespace EditorKit.Workspace.Lsp;

/// <summary>One owner thread and the exact buffers of a trusted session. The host owns the session and local analyzers.</summary>
public sealed class LspProject : IDisposable
{
    private readonly EditorWorkspace workspace = new();
    private readonly LspSession session;
    private readonly ConditionalWeakTable<RenamePreview, object> reviews = new();
    private volatile object generation = new();
    private volatile bool disposed;
    private TextSnapshot[] snapshots = [];
    private CancellationTokenSource? pending;

    public ImmutableArray<WorkspaceDocument> Documents { get; }
    public bool IsConnected => !disposed && session.IsConnected;

    /// <summary>The latest background flush. False means superseded, disconnected or failed;
    /// a successful flush is not a server analysis acknowledgement.</summary>
    public Task<bool> Synchronization { get; private set; } = Task.FromResult(true);

    public LspProject(LspSession session, Func<LspDocument, ILanguageAnalyzer?>? syntax = null)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        if (!session.IsConnected) throw new InvalidOperationException("The language server is not connected.");
        try
        {
            var entries = ImmutableArray.CreateBuilder<WorkspaceDocument>();
            foreach (var (uri, file) in session.Documents)
            {
                var server = session.GetLanguage(file.Document);
                var local = syntax?.Invoke(file);
                entries.Add(workspace.Open(uri, file.Document, _ => Bind(server, local, file.Document.IsReadOnly)));
            }
            Documents = entries.ToImmutable();
            snapshots = [.. Documents.Select(d => d.Buffer.Snapshot)];
            foreach (var entry in Documents) entry.Buffer.Changed += Changed;
        }
        catch { workspace.Dispose(); throw; }
    }

    public WorkspaceDocument? Find(Uri uri) => workspace.Find(uri);

    public bool IsCurrent(DocumentLocation target) => !disposed && workspace.IsCurrent(target);

    public bool IsCurrent(RenamePreview plan) => IsConnected &&
        reviews.TryGetValue(plan, out var owner) && owner == generation;

    public bool TryApplyRename(RenamePreview reviewed) => workspace.TryApplyRename(reviewed, IsCurrent);

    /// <summary>Search only declarations from local providers that analyzed the current revisions.</summary>
    public ProjectHit[] Declarations()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var hits = new List<ProjectHit>();
        foreach (var doc in Documents)
        {
            if (doc.Language.Analyzer is not IDocumentSymbols symbols) continue;
            var text = doc.Buffer.Snapshot;
            foreach (var item in symbols.GetSymbols(text))
            {
                if (item.Selection.Fits(text.Length))
                    hits.Add(new(doc.Uri.AbsoluteUri, item.Name, $"{item.Kind} / {doc.Uri.Segments[^1]}", text, item.Selection));
                if (hits.Count == 2048) return [.. hits];
            }
        }
        return [.. hits];
    }

    private EditorLanguage Bind(EditorLanguage server, ILanguageAnalyzer? local, bool readOnly)
    {
        var actions = server.CodeActions;
        if (session.EnableEditProposals && server.Completion is { } completions)
        {
            var imports = new ImportActions(completions);
            actions = actions == null ? imports : new CodeActionSources(actions, imports);
        }
        return server with
        {
            Analyzer = new ProjectAnalysis(server.Analyzer!, local),
            CodeActions = readOnly ? null : actions,
            Rename = !readOnly && server.Rename is { } rename ? new ReviewedRename(this, rename) : null
        };
    }

    private void Changed(TextChange change)
    {
        if (disposed) return;
        // A grouped rename installs all new snapshots before the first event.
        var prior = snapshots;
        var next = Documents.Select(d => d.Buffer.Snapshot).ToArray();
        if (prior.AsSpan().SequenceEqual(next)) return;
        snapshots = next;
        generation = new();
        CancelFlush();
        pending = new();
        Synchronization = FlushAsync(pending.Token);
        // LSP has no complete, versioned dependency graph. Invalidate untouched
        // consumers too, so outstanding completions and reviews cannot survive.
        for (int i = 0; i < next.Length; i++)
            if (next[i] == prior[i]) workspace.Refresh(Documents[i]);
    }

    private async Task<bool> FlushAsync(CancellationToken token)
    {
        try
        {
            // Local analysis must not queue behind a server request. Explicit LSP
            // queries already synchronize immediately, independently of this debounce.
            await Task.Delay(45, token).ConfigureAwait(false);
            if (!session.IsConnected) return false;
            await session.SynchronizeAsync(token).ConfigureAwait(false);
            return !token.IsCancellationRequested && session.IsConnected;
        }
        catch (Exception e) when (e is OperationCanceledException or TimeoutException or IOException or
            InvalidOperationException || !session.IsConnected) { return false; }
    }

    private void CancelFlush()
    {
        pending?.Cancel();
        pending?.Dispose();
        pending = null;
    }

    private sealed class ReviewedRename(LspProject project, IRenameProvider provider) : IRenameProvider
    {
        public async ValueTask<RenamePreview?> PreviewRenameAsync(TextSnapshot snapshot, int offset, string newName,
            CancellationToken cancellationToken)
        {
            var stamp = project.generation;
            if (!project.IsConnected) return null;
            var plan = await provider.PreviewRenameAsync(snapshot, offset, newName, cancellationToken).ConfigureAwait(false);
            if (plan == null || stamp != project.generation || !project.IsConnected ||
                plan.Documents.Any(d => !project.session.Documents.TryGetValue(d.Uri, out var file) ||
                    file.Document.IsReadOnly || file.Document.Snapshot != d.Snapshot)) return null;
            project.reviews.Add(plan, stamp);
            return plan;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CancelFlush();
        foreach (var entry in Documents) entry.Buffer.Changed -= Changed;
        workspace.Dispose();
        snapshots = [];
    }
}
