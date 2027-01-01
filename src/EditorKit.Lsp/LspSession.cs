using System.Collections.Immutable;
using System.Text.Json;
using EditorKit.Core;
using EditorKit.Shared;
using StreamJsonRpc;

namespace EditorKit.Lsp;

/// <summary>One explicitly shared buffer. RelativePath names it under the workspace; it need not exist on disk.</summary>
public sealed record LspDocument(string RelativePath, string LanguageId, EditorDocument Document);

/// <summary>Fixed, host-approved set of documents and absolute workspace directory for one local server.</summary>
public sealed record LspWorkspace(string RootDirectory, ImmutableArray<LspDocument> Documents)
{
    /// <summary>Opt into plain numbered snippets, local imports and explicit single-document quick fixes.</summary>
    public bool EnableEditProposals { get; init; }

    /// <summary>Bound initialization and each request, including synchronization.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(8);
}

/// <summary>A trusted local language server. Only explicitly registered documents are sent.
/// Dispose when the workspace closes. Start a new session to reconnect or change the document set.</summary>
public sealed class LspSession : IAsyncDisposable
{
    internal sealed class Buffer(Uri uri, LspDocument file)
    {
        public Uri Uri => uri;
        public LspDocument File => file;
        internal sealed record Revision(TextSnapshot Snapshot, int Number);
        private volatile Revision? sent;
        public TextSnapshot Sent => sent?.Snapshot ?? throw new InvalidOperationException("Buffer not open.");
        public int Version => sent?.Number ?? 0;
        internal Revision? Current => sent;
        public EditorLanguage Language { get; set; } = null!;

        internal async Task SynchronizeAsync(LspConnection channel, bool incremental, CancellationToken token)
        {
            var snapshot = file.Document.Snapshot;
            if (snapshot == sent?.Snapshot) return;
            if (snapshot.Length > MaxUnits) throw new InvalidOperationException("LSP document size limit exceeded.");
            int version = checked(Version + 1);
            var before = sent;
            if (before is null)
            {
                sent = new(snapshot, version);
                await channel.NotifyAsync("textDocument/didOpen", new
                {
                    textDocument = new { uri = uri.AbsoluteUri, languageId = file.LanguageId, version, text = snapshot.GetText() }
                }, token).ConfigureAwait(false);
            }
            else
            {
                object change = incremental ? Increment(before.Snapshot, snapshot, token) : new { text = snapshot.GetText() };
                sent = new(snapshot, version);
                await channel.NotifyAsync("textDocument/didChange", new
                {
                    textDocument = new { uri = uri.AbsoluteUri, version }, contentChanges = new[] { change }
                }, token).ConfigureAwait(false);
            }
        }

        private static object Increment(TextSnapshot before, TextSnapshot after, CancellationToken token)
        {
            var edit = SnapshotSplice.Between(before, after, token);
            var start = before.GetPoint(edit.Start);
            return new
            {
                range = new { start = Position(start), end = Position(before.GetPoint(edit.OldEnd)) },
                text = after.GetText(start, after.GetPoint(edit.NewEnd))
            };
        }

        internal static object Position(TextPoint point) => new { line = point.Line, character = point.Column };
    }

    private const int MaxUnits = 262_144;
    private static readonly char[] PathSeparators = ['/', '\\'];
    private readonly Dictionary<string, Buffer> files = new(OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource stopping = new();
    /// <summary>Whether the host opted into local edit proposals for this session.</summary>
    internal bool EnableEditProposals { get; }
    private long revision;
    internal long Revision => Interlocked.Read(ref revision);
    internal bool IsSynchronized => files.Values.All(f => f.File.Document.Snapshot == f.Current?.Snapshot);
    private readonly TimeSpan timeout;
    private readonly LspConnection channel;
    private bool incremental;
    private bool initialized;
    private int closed;

    private LspSession(LspWorkspace workspace, Func<LspConnection> connect)
    {
        if (!Path.IsPathFullyQualified(workspace.RootDirectory) || !Directory.Exists(workspace.RootDirectory) ||
            workspace.Documents.IsDefaultOrEmpty || workspace.Documents.Length > 32 ||
            workspace.Timeout <= TimeSpan.Zero || workspace.Timeout > TimeSpan.FromMinutes(1))
            throw new ArgumentException("Expected a trusted workspace, 1-32 documents and a bounded timeout.", nameof(workspace));
        EnableEditProposals = workspace.EnableEditProposals;
        timeout = workspace.Timeout;
        var seen = new HashSet<EditorDocument>();
        foreach (var file in workspace.Documents)
        {
            ArgumentNullException.ThrowIfNull(file.Document);
            ArgumentException.ThrowIfNullOrWhiteSpace(file.LanguageId);
            ArgumentException.ThrowIfNullOrWhiteSpace(file.RelativePath);
            if (Path.IsPathRooted(file.RelativePath) || file.RelativePath.Split(PathSeparators).Any(s => s is "." or ".." or "") ||
                file.Document.Length > MaxUnits || !seen.Add(file.Document))
                throw new ArgumentException("Expected distinct buffers and workspace-relative document paths.", nameof(workspace));
            var uri = new Uri(Path.GetFullPath(file.RelativePath, workspace.RootDirectory));
            files.Add(uri.AbsoluteUri, new(uri, file));
        }
        Documents = files.Values.ToImmutableDictionary(b => b.Uri, b => b.File);
        channel = connect();
    }

    /// <summary>Exact host-approved URI mapping. Never extended by server replies.</summary>
    internal ImmutableDictionary<Uri, LspDocument> Documents { get; }

    /// <summary>Flush pending changes without asking the server for tokens or folding.
    /// Useful when syntax is local and the server sends versioned diagnostics.</summary>
    internal async ValueTask SynchronizeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pending = files.Values.FirstOrDefault(b => b.Current?.Snapshot != b.File.Document.Snapshot);
        if (pending == null) return;
        await QueryAsync(pending, pending.File.Document.Snapshot, false,
            static (_, _) => Task.FromResult(true), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Launch an explicitly selected executable without a shell. A separate process is not a sandbox.</summary>
    public static Task<LspSession> StartAsync(LspWorkspace workspace, string executable, IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default) =>
        OpenAsync(workspace, () => LspConnection.Launch(workspace.RootDirectory, executable, arguments), cancellationToken);

    /// <summary>Use an existing trusted stdio-style connection. Takes ownership of both streams after validation.</summary>
    public static Task<LspSession> ConnectAsync(LspWorkspace workspace, Stream toServer, Stream fromServer,
        CancellationToken cancellationToken = default) =>
        OpenAsync(workspace, () => new(toServer, fromServer), cancellationToken);

    /// <summary>Only capabilities advertised during initialization are attached to this buffer.</summary>
    public EditorLanguage GetLanguage(EditorDocument document) =>
        files.Values.Single(f => f.File.Document == document).Language;

    /// <summary>Whether the transport is still open, not a guarantee of server responsiveness.</summary>
    public bool IsConnected => Volatile.Read(ref closed) == 0 && channel.IsConnected;

    private static async Task<LspSession> OpenAsync(LspWorkspace workspace, Func<LspConnection> connect, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        token.ThrowIfCancellationRequested();
        var session = new LspSession(workspace, connect);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(workspace.Timeout);
        try
        {
            await session.InitializeAsync(workspace.RootDirectory, startup.Token).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task InitializeAsync(string root, CancellationToken token)
    {
        channel.Listen(PublishDiagnostics);
        var hello = new
        {
            processId = Environment.ProcessId, rootUri = new Uri(Path.GetFullPath(root)).AbsoluteUri,
            capabilities = new
            {
                general = new { positionEncodings = new[] { "utf-16" } },
                workspace = new { applyEdit = false, workspaceEdit = new { documentChanges = true } },
                textDocument = new
                {
                    publishDiagnostics = new { versionSupport = true },
                    foldingRange = new { lineFoldingOnly = true, rangeLimit = LspResults.MaxFolds },
                    completion = new { completionItem = new { snippetSupport = EnableEditProposals, labelDetailsSupport = true } },
                    codeAction = new { codeActionLiteralSupport = new { codeActionKind = new { valueSet = new[] { "quickfix" } } } },
                    signatureHelp = new { signatureInformation = new { parameterInformation = new { labelOffsetSupport = true } } },
                    semanticTokens = new
                    {
                        requests = new { full = true }, tokenTypes = LspResults.TokenTypes,
                        tokenModifiers = Array.Empty<string>(), formats = new[] { "relative" }
                    }
                }
            }
        };
        var reply = await channel.RequestAsync("initialize", hello, token).ConfigureAwait(false);
        var caps = reply.GetProperty("capabilities");
        if (caps.TryGetProperty("positionEncoding", out var encoding) && encoding.GetString() != "utf-16")
            throw new NotSupportedException("The server must support UTF-16 positions.");
        var sync = caps.GetProperty("textDocumentSync");
        if (sync.ValueKind == JsonValueKind.Object)
        {
            if (!sync.TryGetProperty("openClose", out var opens) || !opens.GetBoolean())
                throw new NotSupportedException("The server must support opening buffers.");
            sync = sync.GetProperty("change");
        }
        incremental = sync.GetInt32() switch
        {
            1 => false, 2 => true,
            _ => throw new NotSupportedException("The server must support document changes.")
        };
        await channel.NotifyAsync("initialized", new { }, token).ConfigureAwait(false);
        foreach (var file in files.Values)
        {
            file.Language = LspLanguage.Create(this, file, caps);
            await file.SynchronizeAsync(channel, incremental, token).ConfigureAwait(false);
        }
        initialized = true;
    }

    private void PublishDiagnostics(string uri, JsonElement diagnostics, int? version = null)
    {
        if (Resolve(uri) is not { Current: { } revision } target || revision.Number != version ||
            target.File.Document.Snapshot != revision.Snapshot ||
            target.Language.Analyzer is not LspLanguage language) return;
        language.Publish(revision.Snapshot, diagnostics);
    }

    internal Buffer? Resolve(string? uri) =>
        uri?.StartsWith("file:", StringComparison.OrdinalIgnoreCase) == true &&
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && parsed.IsFile
            ? files.GetValueOrDefault(parsed.AbsoluteUri) : null;

    // One writer for document synchronization. Check all participating snapshots
    // before dispatch and again after a reply, even if the caret has not moved.
    internal async ValueTask<T> QueryAsync<T>(Buffer file, TextSnapshot snapshot, T unavailable,
        Func<LspConnection, CancellationToken, Task<T>> query, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsConnected || file.File.Document.Snapshot != snapshot) return unavailable;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        deadline.CancelAfter(timeout);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, deadline.Token);
        await gate.WaitAsync(request.Token).ConfigureAwait(false);
        try
        {
            if (file.File.Document.Snapshot != snapshot) return unavailable;
            await channel.DrainAsync(request.Token).ConfigureAwait(false);
            if (!IsSynchronized) Interlocked.Increment(ref revision);
            foreach (var entry in files.Values)
            {
                request.Token.ThrowIfCancellationRequested();
                await entry.SynchronizeAsync(channel, incremental, deadline.Token).ConfigureAwait(false);
            }
            if (file.Sent != snapshot || !IsSynchronized) return unavailable;
            T result = await query(channel, request.Token).ConfigureAwait(false);
            request.Token.ThrowIfCancellationRequested();
            return IsSynchronized ? result : unavailable;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            // Do not leave a possibly half-written change or an unresponsive server in use.
            await AbortAsync().ConfigureAwait(false);
            throw new TimeoutException("Language server deadline exceeded.");
        }
        catch (Exception error) when (error is ConnectionLostException or IOException)
        {
            await AbortAsync().ConfigureAwait(false);
            throw;
        }
        finally { gate.Release(); }
    }

    private async ValueTask AbortAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        stopping.Cancel();
        await channel.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>Cancel work, close open documents, request shutdown and stop the owned process on timeout.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        stopping.Cancel();
        try
        {
            if (!initialized || !channel.IsConnected) return;
            using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await gate.WaitAsync(grace.Token).ConfigureAwait(false);
            try
            {
                foreach (var file in files.Values)
                    await channel.NotifyAsync("textDocument/didClose",
                        new { textDocument = new { uri = file.Uri.AbsoluteUri } }, grace.Token).ConfigureAwait(false);
                await channel.ShutdownAsync(grace.Token).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or ConnectionLostException
            or RemoteRpcException or ObjectDisposedException) { }
        finally { await channel.DisposeAsync().ConfigureAwait(false); }
    }
}
