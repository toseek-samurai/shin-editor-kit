using EditorKit.Core;

namespace EditorKit.Workspace;

/// <summary>Keep the buffer and undo stack when the host replaces a dependency.</summary>
public sealed class WorkspaceDocument
{
    private CancellationTokenSource? pending;
    private bool closed;
    private readonly SymbolIndex symbols;
    internal object Identity { get; } = new();
    internal Func<BindingContext, EditorLanguage> Bind { get; private set; }
    internal HashSet<object> Dependencies { get; set; } = [];
    public Uri Uri { get; }
    public EditorDocument Buffer { get; }
    public EditorLanguage Language { get; private set; } = new();
    public event Action<EditorLanguage>? LanguageChanged;

    internal WorkspaceDocument(Uri uri, EditorDocument buffer, Func<BindingContext, EditorLanguage> bind, SymbolIndex symbols)
    {
        (Uri, Buffer, Bind) = (uri, buffer, bind);
        this.symbols = symbols;
        buffer.Changed += Edited;
    }

    public LanguageRequest Capture()
    {
        ObjectDisposedException.ThrowIf(closed, this);
        pending ??= new();
        return new(Identity, Buffer.Snapshot, Language, pending.Token);
    }

    private void Edited(TextChange _) => Invalidate();

    public bool TryIndex(LanguageRequest request, IEnumerable<SymbolOccurrence> occurrences)
    {
        if (!request.IsCurrent(this)) return false;
        symbols.Set(Uri, request.Snapshot, Buffer.IsReadOnly, occurrences);
        return true;
    }

    internal void Invalidate()
    {
        symbols.Remove(Uri);
        var previous = pending;
        pending = null;
        if (previous == null) return;
        previous.Cancel();
        previous.Dispose();
    }

    internal void Replace(EditorLanguage language)
    {
        Language = language;
        LanguageChanged?.Invoke(language);
    }

    internal void Detach()
    {
        closed = true;
        Buffer.Changed -= Edited;
        Invalidate();
        symbols.Forget(Uri);
        Dependencies.Clear();
        Bind = static _ => new();
        Replace(new());
        LanguageChanged = null;
    }
}

/// <summary>Pass the token to workers. Check IsCurrent on the owner thread before showing or applying a result.</summary>
public sealed class LanguageRequest
{
    private readonly object owner;
    internal LanguageRequest(object owner, TextSnapshot snapshot, EditorLanguage language, CancellationToken token) =>
        (this.owner, Snapshot, Language, Token) = (owner, snapshot, language, token);

    public TextSnapshot Snapshot { get; }
    public EditorLanguage Language { get; }
    public CancellationToken Token { get; }

    public bool IsCurrent(WorkspaceDocument document) =>
        owner == document.Identity && !Token.IsCancellationRequested && document.Buffer.Snapshot == Snapshot &&
        ReferenceEquals(document.Language, Language);
}
