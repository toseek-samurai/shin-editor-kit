using System.IO.Pipelines;
using System.Text.Json;
using EditorKit.Core;
using EditorKit.Lsp;
using EditorKit.TreeSitter;
using EditorKit.Workspace.Lsp;
using StreamJsonRpc;

namespace EditorKit.Workspace.Tests;

public sealed class LspProjectTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Peek_and_references_are_distinct_and_only_return_known_buffers()
    {
        using var peer = new Peer();
        await using var session = await peer.ConnectAsync(Stop);
        using var project = new LspProject(session);
        var consumer = project.Find(peer.ConsumerUri)!;
        var text = peer.Consumer.Snapshot;
        var target = Assert.Single(await ProjectSearch.SymbolsAsync(ProjectAction.Peek, consumer.Uri.AbsoluteUri,
            "main.py", consumer.Language, text, new(1, 3), Stop));
        Assert.Same(peer.Library.Snapshot, target.Text);
        Assert.Equal(peer.LibraryUri.AbsoluteUri, target.Key);
        Assert.Equal((1, 0), (peer.Definitions, peer.References));
        var library = project.Find(peer.LibraryUri)!;
        var hit = Assert.Single(await ProjectSearch.SymbolsAsync(ProjectAction.References, library.Uri.AbsoluteUri,
            "library.py", library.Language, peer.Library.Snapshot, new(0, 5), Stop));
        Assert.Same(text, hit.Text);
        Assert.Equal((1, 1), (peer.Definitions, peer.References));
        Assert.Null(project.Find(new("file:///not-approved.py")));
        var location = new DocumentLocation(library.Uri, target.Text!, target.Span!.Value);
        Assert.True(project.IsCurrent(location));
        peer.Library.Replace(default, default, "\n");
        Assert.False(project.IsCurrent(location));
    }

    [Fact]
    public async Task Import_review_uses_exact_primary_edit_and_keeps_distinct_origins()
    {
        using var peer = new Peer();
        await using var session = await peer.ConnectAsync(Stop);
        using var project = new LspProject(session);
        var doc = project.Find(peer.ConsumerUri)!;
        var ticket = doc.Capture();
        var actions = await ticket.Language.CodeActions!.GetActionsAsync(ticket.Snapshot, new(3, 0), Stop);
        Assert.Equal(2, actions.Length);
        Assert.Contains("library", actions[0].Title);
        Assert.Contains("alternative", actions[1].Title);
        Assert.Equal("from library import price\n", Assert.Single(actions[0].Edits).Text);
        Assert.Same(ticket.Snapshot, peer.Consumer.Snapshot);
        Assert.Empty(await doc.Language.CodeActions!.GetActionsAsync(ticket.Snapshot, new(2, 2), Stop));
        peer.Library.Replace(default, default, "\n");
        Assert.False(ticket.IsCurrent(doc));
        var fresh = doc.Capture();
        var edits = await fresh.Language.CodeActions!.GetActionsAsync(fresh.Snapshot, new(2, 5), Stop);
        Assert.True(fresh.IsCurrent(doc));
        Assert.True(edits[0].TryApply(peer.Consumer));
        Assert.Equal("from library import price\n#\nprice(3)", peer.Consumer.GetText());
        peer.Consumer.Undo();
        Assert.Equal(ticket.Snapshot.GetText(), peer.Consumer.GetText());
    }

    [Fact]
    public async Task Read_only_and_default_clients_do_not_offer_import_actions()
    {
        using var peer = new Peer();
        await using (var session = await peer.ConnectAsync(Stop, edits: false))
        using (var project = new LspProject(session))
        {
            var language = project.Find(peer.ConsumerUri)!.Language;
            Assert.Null(language.CodeActions);
            Assert.DoesNotContain(await language.Completion!.CompleteAsync(new(peer.Consumer.Snapshot, 7), Stop),
                item => !item.AdditionalEdits.IsEmpty);
        }
        using var pinned = new Peer();
        await using var live = await pinned.ConnectAsync(Stop, readOnly: true);
        using var guarded = new LspProject(live);
        Assert.Null(guarded.Find(pinned.ConsumerUri)!.Language.CodeActions);
        Assert.Null(guarded.Find(pinned.ConsumerUri)!.Language.Rename);
        Assert.Null(await guarded.Find(pinned.LibraryUri)!.Language.Rename!
            .PreviewRenameAsync(pinned.Library.Snapshot, 5, "subtotal", Stop));
    }

    [Fact]
    public async Task Reviewed_rename_is_scoped_to_its_issuer_and_whole_project_revision()
    {
        using var peer = new Peer();
        await using var session = await peer.ConnectAsync(Stop);
        using var project = new LspProject(session);
        var doc = project.Find(peer.ConsumerUri)!;
        ValueTask<RenamePreview?> Request() => doc.Language.Rename!.PreviewRenameAsync(doc.Buffer.Snapshot, 4, "subtotal", Stop);
        var first = Assert.IsType<RenamePreview>(await Request());
        Assert.True(project.IsCurrent(first));
        Assert.False(project.TryApplyRename(first with { }));
        peer.Unrelated.Replace(default, default, "#\n");
        Assert.False(project.TryApplyRename(first));
        var current = Assert.IsType<RenamePreview>(await Request());
        Assert.True(project.TryApplyRename(current));
        Assert.False(project.TryApplyRename(current));
        Assert.Contains("subtotal", peer.Library.GetText());
        Assert.Contains("subtotal", peer.Consumer.GetText());
        peer.Library.Undo();
        Assert.False(peer.Consumer.IsModified);
        Assert.False(peer.Library.IsModified);
        Assert.True(peer.Unrelated.IsModified);
    }

    [Fact]
    public async Task Local_outline_survives_late_diagnostics_and_session_close()
    {
        using var peer = new Peer();
        await using var session = await peer.ConnectAsync(Stop);
        using var syntax = new SyntaxDocument(peer.Library, ".py");
        using var project = new LspProject(session, f => f.Document == peer.Library ? syntax : null);
        var doc = project.Find(peer.LibraryUri)!;
        var snapshot = peer.Library.Snapshot;
        var analyzer = doc.Language.Analyzer!;
        var local = await analyzer.AnalyzeAsync(snapshot, Stop);
        Assert.NotEmpty(local.Tokens);
        Assert.Equal("price", Assert.Single(project.Declarations()).Name);
        var reports = Assert.IsAssignableFrom<IVersionedDiagnostics>(analyzer);
        var arrival = new TaskCompletionSource<TextSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        reports.DiagnosticsChanged += text => arrival.TrySetResult(text);
        await peer.WarnAsync();
        Assert.Same(snapshot, await arrival.Task.WaitAsync(TimeSpan.FromSeconds(3), Stop));
        Assert.Equal("test", Assert.Single(reports.GetDiagnostics(snapshot)).Code);
        peer.Unrelated.Replace(default, default, " ");
        Assert.True(reports.GetDiagnostics(snapshot).IsDefault);
        Assert.True(await project.Synchronization.WaitAsync(TimeSpan.FromSeconds(3), Stop));
        Assert.True(reports.GetDiagnostics(snapshot).IsDefault);
        await session.DisposeAsync();
        Assert.False(project.IsConnected);
        peer.Library.Replace(default, default, "\n");
        Assert.Empty(project.Declarations());
        var result = await doc.Language.Analyzer!.AnalyzeAsync(peer.Library.Snapshot, Stop);
        Assert.NotEmpty(result.Tokens);
        Assert.Equal("price", Assert.Single(project.Declarations()).Name);
        project.Dispose();
        Assert.Null(project.Find(peer.LibraryUri));
    }

    [Fact]
    public async Task Blocked_navigation_does_not_delay_local_syntax_or_publish_old_targets()
    {
        using var peer = new Peer { HoldDefinition = true };
        await using var session = await peer.ConnectAsync(Stop);
        using var syntax = new SyntaxDocument(peer.Library, ".py");
        using var project = new LspProject(session, f => f.Document == peer.Library ? syntax : null);
        var source = project.Find(peer.ConsumerUri)!;
        var pending = source.Language.Navigation!.GetTargetsAsync(peer.Consumer.Snapshot, 3, SymbolQuery.Definition, Stop);
        await peer.Started.Task.WaitAsync(TimeSpan.FromSeconds(3), Stop);
        try
        {
            peer.Library.Replace(default, default, "# one\n");
            var superseded = project.Synchronization;
            peer.Library.Replace(default, default, "# two\n");
            Assert.False(await superseded.WaitAsync(TimeSpan.FromSeconds(2), Stop));
            var library = project.Find(peer.LibraryUri)!;
            var report = await library.Language.Analyzer!.AnalyzeAsync(peer.Library.Snapshot, Stop)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(2), Stop);
            Assert.NotEmpty(report.Tokens);
            Assert.False(pending.IsCompleted);
            Assert.Equal(2, peer.Library.Snapshot.GetPoint(Assert.Single(project.Declarations()).Span!.Value.Start).Line);
        }
        finally { peer.Release.TrySetResult(); }
        Assert.Null(await pending);
        Assert.True(await project.Synchronization.WaitAsync(TimeSpan.FromSeconds(3), Stop));
        Assert.Equal(2, await peer.Changed.Task.WaitAsync(TimeSpan.FromSeconds(3), Stop));
    }

    private sealed class Peer : IDisposable
    {
        private readonly Pipe input = new(), output = new();
        private readonly JsonRpc server;
        public int Definitions { get; private set; }
        public int References { get; private set; }
        public bool HoldDefinition { get; init; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<int> Changed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public EditorDocument Consumer { get; } = new("#\nprice(3)");
        public EditorDocument Library { get; } = new("def price(n):\n    return n * 25\n");
        public EditorDocument Unrelated { get; } = new("pass");
        public Uri ConsumerUri { get; } = new(Path.Combine(AppContext.BaseDirectory, "main.py"));
        public Uri LibraryUri { get; } = new(Path.Combine(AppContext.BaseDirectory, "library.py"));

        private static object Range(int line, int start, int end) =>
            new { start = new { line, character = start }, end = new { line, character = end } };

        public Peer()
        {
            server = new(new HeaderDelimitedMessageHandler(output.Writer, input.Reader, new SystemTextJsonFormatter()));
            Map("initialize", (JsonElement _) => new { capabilities = new
            {
                textDocumentSync = 2, renameProvider = true, definitionProvider = true, referencesProvider = true,
                completionProvider = new { }
            } });
            Map("textDocument/didChange", (Action<JsonElement>)(args =>
                Changed.TrySetResult(args.GetProperty("textDocument").GetProperty("version").GetInt32())));
            Map("textDocument/definition", async (JsonElement _) =>
            {
                Definitions++;
                Started.TrySetResult();
                if (HoldDefinition) await Release.Task;
                return new { targetUri = LibraryUri.AbsoluteUri, targetSelectionRange = Range(0, 4, 9) };
            });
            Map("textDocument/references", (JsonElement _) =>
            {
                References++;
                return new[] { new { uri = ConsumerUri.AbsoluteUri, range = Range(1, 0, 5) },
                    new { uri = "file:///not-approved.py", range = Range(0, 0, 5) } };
            });
            Map("textDocument/rename", (JsonElement _) => new { changes = new Dictionary<string, object>
            {
                [ConsumerUri.AbsoluteUri] = new[] { new { range = Range(1, 0, 5), newText = "subtotal" } },
                [LibraryUri.AbsoluteUri] = new[] { new { range = Range(0, 4, 9), newText = "subtotal" } }
            } });
            Map("textDocument/completion", Completions);
            server.AddLocalRpcMethod("shutdown", () => { });
            server.StartListening();

            void Map(string method, Delegate handler) => server.AddLocalRpcMethod(handler.Method, handler.Target,
                new JsonRpcMethodAttribute(method) { UseSingleObjectParameterDeserialization = true });
        }

        private static object[] Completions(JsonElement _)
        {
            object Option(string module, string label = "price", string insert = "price", int replace = 0) => new
            {
                label, labelDetails = new { description = module },
                textEdit = new { range = Range(1, 0, 5), newText = insert },
                additionalTextEdits = new[] { new { range = Range(0, 0, replace), newText = $"from {module} import price\n" } }
            };
            return [Option("library"), Option("also", "pricey"), Option("partial", insert: "price()"),
                Option("rewrite", replace: 1), Option("alternative")];
        }

        public Task WarnAsync() => server.NotifyWithParameterObjectAsync("textDocument/publishDiagnostics",
            new { uri = LibraryUri.AbsoluteUri, version = 1, diagnostics = new[]
                { new { range = Range(0, 4, 9), code = "test", message = "Check price", severity = 2 } } });

        public Task<LspSession> ConnectAsync(CancellationToken token, bool edits = true, bool readOnly = false) =>
            LspSession.ConnectAsync(new(AppContext.BaseDirectory,
                [new("main.py", "python", readOnly ? EditorDocument.ReadOnly(Consumer.Snapshot) : Consumer),
                 new("library.py", "python", Library), new("other.py", "python", Unrelated)])
                { EnableEditProposals = edits }, input.Writer.AsStream(), output.Reader.AsStream(), token);

        public void Dispose()
        {
            Release.TrySetResult();
            server.Dispose();
        }
    }
}
