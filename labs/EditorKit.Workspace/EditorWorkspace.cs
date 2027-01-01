using EditorKit.Core;

namespace EditorKit.Workspace;

/// <summary>A host-defined fact. The same name in another workspace cannot share values.</summary>
public sealed record ContextKey<T>(string Name) where T : class;

/// <summary>Read immutable exports during binding only. Missing exports are dependencies too.</summary>
public sealed class BindingContext
{
    private readonly Dictionary<object, object> facts;
    internal readonly HashSet<object> Reads = [];
    internal BindingContext(Dictionary<object, object> facts) => this.facts = facts;

    public T? Get<T>(ContextKey<T> key) where T : class
    {
        Reads.Add(key);
        return (T?)facts.GetValueOrDefault(key);
    }
}

/// <summary>One owner thread and one authorization scope. No file or network discovery.</summary>
public sealed class EditorWorkspace : IDisposable
{
    private readonly Dictionary<Uri, WorkspaceDocument> documents = [];
    private readonly HashSet<EditorDocument> buffers = [];
    private readonly Dictionary<object, object> facts = [];
    private readonly Dictionary<object, HashSet<WorkspaceDocument>> readers = [];
    private bool disposed;
    public SymbolIndex Symbols { get; } = new();

    public WorkspaceDocument Open(Uri uri, EditorDocument buffer, Func<BindingContext, EditorLanguage> bind)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!uri.IsAbsoluteUri || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new ArgumentException("Use an absolute document URI without credentials or fragment.", nameof(uri));
        if (documents.ContainsKey(uri) || buffers.Contains(buffer))
            throw new ArgumentException("Document already open.", nameof(uri));
        var document = new WorkspaceDocument(uri, buffer, bind, Symbols);
        documents.Add(uri, document);
        buffers.Add(buffer);
        try { Bind(document); }
        catch { Close(uri); throw; }
        return document;
    }

    public WorkspaceDocument? Find(Uri uri) => documents.GetValueOrDefault(uri);

    /// <summary>Apply a reviewed proposal to existing buffers. Supply the issuing provider's
    /// revision check for projects that don't use the built-in symbol index.</summary>
    public bool TryApplyRename(RenamePreview preview, Func<RenamePreview, bool>? isCurrent = null)
    {
        if (disposed || preview.Documents.IsDefaultOrEmpty || preview.Documents.Length > 128) return false;
        if (!(isCurrent ?? Symbols.IsCurrent)(preview) || disposed) return false;
        var batch = new (EditorDocument, RenameDocument)[preview.Documents.Length];
        for (int i = 0; i < batch.Length; i++)
        {
            var plan = preview.Documents[i];
            if (plan?.Uri == null || Find(plan.Uri) is not { } target) return false;
            batch[i] = (target.Buffer, plan);
        }
        return EditorDocument.TryBatch(batch);
    }

    public bool IsCurrent(DocumentLocation location) =>
        Find(location.Uri)?.Buffer.Snapshot == location.Snapshot && Editable(location.Snapshot, location.Span);

    internal static bool Editable(TextSnapshot snapshot, TextSpan span)
    {
        bool Boundary(int offset) => snapshot.GetOffset(snapshot.Clamp(snapshot.GetPoint(offset))) == offset;
        return span.Fits(snapshot.Length) && Boundary(span.Start) && Boundary(span.End);
    }

    public void Close(Uri uri)
    {
        if (!documents.Remove(uri, out var document)) return;
        buffers.Remove(document.Buffer);
        document.Buffer.CloseHistoryGroups();
        Unsubscribe(document);
        document.Detach();
    }

    /// <summary>Publish immutable metadata, or null to revoke it. Equal values do not invalidate consumers.</summary>
    public void Publish<T>(ContextKey<T> key, T? value) where T : class
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (EqualityComparer<T>.Default.Equals((T?)facts.GetValueOrDefault(key), value)) return;
        if (value is null) facts.Remove(key);
        else facts[key] = value;
        if (!readers.TryGetValue(key, out var affected)) return;
        // Invalidate all old results before any view can observe the new context.
        var batch = affected.ToArray();
        foreach (var doc in batch) doc.Invalidate();
        List<Exception>? errors = null;
        foreach (var doc in batch)
        {
            if (Find(doc.Uri) != doc) continue;
            try { Bind(doc); }
            catch (Exception error) { (errors ??= []).Add(error); }
        }
        if (errors != null) throw new AggregateException(errors);
    }

    /// <summary>Re-evaluate a host binding without closing the document or detaching its view.</summary>
    public void Refresh(WorkspaceDocument document)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (Find(document.Uri) != document) throw new ArgumentException("Document is not open here.", nameof(document));
        document.Invalidate();
        Bind(document);
    }

    private void Bind(WorkspaceDocument document)
    {
        var context = new BindingContext(facts);
        EditorLanguage language;
        try { language = document.Bind(context); }
        catch
        {
            // Never leave stale language services attached when a contract is revoked.
            document.Replace(new());
            throw;
        }
        Unsubscribe(document);
        document.Dependencies = context.Reads;
        foreach (var key in context.Reads)
        {
            if (!readers.TryGetValue(key, out var set)) readers.Add(key, set = []);
            set.Add(document);
        }
        document.Replace(language);
    }

    private void Unsubscribe(WorkspaceDocument document)
    {
        foreach (var key in document.Dependencies)
            if (readers.TryGetValue(key, out var set) && set.Remove(document) && set.Count == 0)
                readers.Remove(key);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        facts.Clear();
        foreach (var uri in documents.Keys.ToArray()) Close(uri);
    }
}
