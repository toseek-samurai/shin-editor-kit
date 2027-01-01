using System.IO.Pipelines;
using System.Text.Json;
using EditorKit.Core;
using EditorKit.Lsp;
using StreamJsonRpc;

namespace EditorKit.Tests;

public sealed class LspTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;
    private static object Range(int start, int end, int line = 0) =>
        new { start = new { line, character = start }, end = new { line, character = end } };

    private sealed class Peer : IDisposable
    {
        private readonly Pipe inbound = new(), outbound = new();
        private readonly JsonRpc server;
        public EditorDocument Source { get; } = new("int total;\r\n");
        public EditorDocument Header { get; } = new("int total;");
        public string MainUri => new Uri(Path.Combine(AppContext.BaseDirectory, "sample.cpp")).AbsoluteUri;
        public string HeaderUri => new Uri(Path.Combine(AppContext.BaseDirectory, "sample.hpp")).AbsoluteUri;
        public TaskCompletionSource<JsonElement> Change { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Request { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Response { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public object? Preview { get; set; }
        public object? Candidates { get; set; }
        public object? Actions { get; set; }
        public object? Folds { get; set; }
        public int FoldRequests { get; private set; }
        public bool Extended { get; set; }
        public bool Delayed { get; set; }
        public string Encoding { get; set; } = "utf-16";
        public int Mode { get; set; } = 2;

        public Peer()
        {
            server = new JsonRpc(new HeaderDelimitedMessageHandler(outbound.Writer, inbound.Reader, new SystemTextJsonFormatter()));
            Map("initialize", Initialize);
            Map("textDocument/didChange", (Action<JsonElement>)(args => Change.TrySetResult(args.Clone())));
            Map("textDocument/rename", RenameAsync);
            Map("textDocument/definition", (JsonElement _) => new { uri = HeaderUri, range = Range(4, 9) });
            Map("textDocument/references", (JsonElement _) => new[]
            {
                new { uri = MainUri, range = Range(4, 9) }, new { uri = "file:///outside.cpp", range = Range(4, 9) }
            });
            Map("textDocument/codeAction", (JsonElement _) => JsonSerializer.SerializeToElement(Actions));
            Map("textDocument/completion", (JsonElement _) => JsonSerializer.SerializeToElement(Candidates));
            Map("textDocument/foldingRange", (JsonElement _) =>
            {
                FoldRequests++;
                return JsonSerializer.SerializeToElement(Folds);
            });
            Map("textDocument/semanticTokens/full", (JsonElement _) => new { data = new[] { 0, 0, 3, 1, 0, 0, 4, 5, 0, 0 } });
            server.AddLocalRpcMethod("shutdown", () => { });

            void Map(string method, Delegate handler) => server.AddLocalRpcMethod(handler.Method, handler.Target,
                new JsonRpcMethodAttribute(method) { UseSingleObjectParameterDeserialization = true });
            server.StartListening();
        }

        public Task<LspSession> OpenAsync(CancellationToken token, TimeSpan? timeout = null, EditorDocument? source = null) =>
            LspSession.ConnectAsync(new(AppContext.BaseDirectory,
                [new("sample.cpp", "cpp", source ?? Source), new("sample.hpp", "cpp", Header)])
                { Timeout = timeout ?? TimeSpan.FromSeconds(4), EnableEditProposals = Extended },
                inbound.Writer.AsStream(), outbound.Reader.AsStream(), token);

        private JsonElement Initialize(JsonElement _) => JsonSerializer.SerializeToElement(new
        {
            capabilities = new
            {
                positionEncoding = Encoding, textDocumentSync = Mode, renameProvider = true,
                foldingRangeProvider = Folds != null,
                definitionProvider = true, referencesProvider = true, codeActionProvider = true, completionProvider = new { },
                semanticTokensProvider = new { full = true, legend = new { tokenTypes = new[] { "variable", "class" } } }
            }
        });

        private async Task<JsonElement> RenameAsync(JsonElement _)
        {
            Request.TrySetResult();
            if (Delayed) await Response.Task;
            return JsonSerializer.SerializeToElement(Preview);
        }

        public Task ReportAsync(int? version, string message) =>
            server.NotifyWithParameterObjectAsync("textDocument/publishDiagnostics",
                new { uri = MainUri, version, diagnostics = new[] { new { range = Range(4, 9), message, severity = 2 } } });

        public void Dispose()
        {
            Response.TrySetResult();
            server.Dispose();
        }
    }

    [Fact]
    public async Task Known_buffers_resolve_without_opening_external_files()
    {
        using var peer = new Peer();
        await using var client = await peer.OpenAsync(Stop);
        var language = client.GetLanguage(peer.Source);
        Assert.Null(language.Signatures);
        var snapshot = peer.Source.Snapshot;
        var tokens = await language.Analyzer!.AnalyzeAsync(snapshot, Stop);
        Assert.False(tokens.HasDiagnosticReport);
        Assert.Equal([TokenKind.Type, TokenKind.Variable], tokens.Tokens.Select(t => t.Kind));
        var targets = await language.Navigation!.GetTargetsAsync(snapshot, 5, Stop);
        Assert.Equal(peer.Header.Snapshot, targets!.ExternalDefinition!.Snapshot);
        Assert.Equal(new TextSpan(4, 5), Assert.Single(targets.References));
        Assert.Empty(targets.ExternalReferences);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Changes_cover_the_previous_revision_even_after_skipping_edits(int mode)
    {
        using var peer = new Peer { Mode = mode };
        await using var client = await peer.OpenAsync(Stop);
        var previous = peer.Source.Snapshot;
        peer.Source.Replace(default, default, " ");
        peer.Source.Replace(default, default, " ");
        var lang = client.GetLanguage(peer.Source);
        Assert.Empty((await lang.Analyzer!.AnalyzeAsync(previous, Stop)).Tokens);
        _ = await lang.Analyzer.AnalyzeAsync(peer.Source.Snapshot, Stop);
        var args = await peer.Change.Task.WaitAsync(TimeSpan.FromSeconds(2), Stop);
        Assert.Equal(2, args.GetProperty("textDocument").GetProperty("version").GetInt32());
        var change = args.GetProperty("contentChanges")[0];
        Assert.Equal(mode == 2 ? "  " : peer.Source.GetText(), change.GetProperty("text").GetString());
        Assert.Equal(0, peer.FoldRequests);
        Assert.Equal(mode == 2, change.TryGetProperty("range", out var range));
        if (mode == 2)
        {
            Assert.Equal(0, range.GetProperty("end").GetProperty("line").GetInt32());
            Assert.Equal(0, range.GetProperty("end").GetProperty("character").GetInt32());
        }
    }

    [Theory]
    [InlineData("x\r\ny", "x\ny", 0, 1, 1, 0, "\n")]
    [InlineData("x\ny", "x\r\ny", 0, 1, 1, 0, "\r\n")]
    [InlineData("x\r\ny", "x\ry", 0, 1, 1, 0, "\r")]
    [InlineData("p\na\U0001F600b", "p\na\U0001F601b", 1, 1, 1, 3, "\U0001F601")]
    [InlineData("p\na\U0001F600b", "p\na\U0001F600", 1, 3, 1, 4, "")]
    public async Task Incremental_ranges_do_not_split_scalars_or_newlines(string oldText, string newText,
        int row, int column, int endRow, int endColumn, string insert)
    {
        using var peer = new Peer();
        var doc = new EditorDocument(oldText);
        await using var client = await peer.OpenAsync(Stop, source: doc);
        doc.Replace(default, doc.End, newText);
        await client.GetLanguage(doc).Analyzer!.AnalyzeAsync(doc.Snapshot, Stop);
        var change = (await peer.Change.Task.WaitAsync(TimeSpan.FromSeconds(2), Stop)).GetProperty("contentChanges")[0];
        var range = change.GetProperty("range");
        Assert.Equal((row, column), Read(range.GetProperty("start")));
        Assert.Equal((endRow, endColumn), Read(range.GetProperty("end")));
        Assert.Equal(insert, change.GetProperty("text").GetString());

        static (int, int) Read(JsonElement p) => (p.GetProperty("line").GetInt32(), p.GetProperty("character").GetInt32());
    }

    [Fact]
    public async Task Only_nested_bounded_folding_ranges_reach_the_view()
    {
        using var peer = new Peer { Folds = new object[]
        {
            new { startLine = 1, endLine = 3 }, new { startLine = 0, endLine = 4 },
            new { startLine = 0, endLine = 3 }, new { startLine = 2, endLine = 5 },
            new { startLine = 3, endLine = 4 }, new { startLine = 2, endLine = 6 },
            new { startLine = 1, endLine = int.MinValue }, new { startLine = "1" }
        }};
        var doc = new EditorDocument("a {\n  b {\n    c;\n  }\n}\n");
        await using var client = await peer.OpenAsync(Stop, source: doc);
        var result = await client.GetLanguage(doc).Analyzer!.AnalyzeAsync(doc.Snapshot, Stop);
        Assert.Equal(1, peer.FoldRequests);
        Assert.Equal([new FoldRange(0, 4), new FoldRange(1, 3)], result.Folds);
    }

    [Fact]
    public async Task Multi_document_preview_preserves_versions_and_does_not_apply_edits()
    {
        using var peer = new Peer();
        var edits = new[] { new { range = Range(4, 9), newText = "count" } };
        peer.Preview = new { documentChanges = new[] {
            new { textDocument = new { uri = peer.MainUri, version = 1 }, edits },
            new { textDocument = new { uri = peer.HeaderUri, version = 1 }, edits }
        } };
        await using var client = await peer.OpenAsync(Stop);
        var before = peer.Source.Snapshot;
        var provider = client.GetLanguage(peer.Source).Rename!;
        var result = await provider.PreviewRenameAsync(before, 5, "count", Stop);
        Assert.Equal(2, result!.Documents.Length);
        Assert.Equal(before, result.Documents[0].Snapshot);
        Assert.Same(peer.Header.Snapshot, result.Documents[1].Snapshot);
        Assert.Equal(new TextEdit(new(0, 4), new(0, 9), "count"), Assert.Single(result.Documents[1].Edits));
        Assert.Same(before, peer.Source.Snapshot);
        Assert.False(peer.Header.CanUndo);
        peer.Header.Replace(default, default, " ");
        Assert.Null(await provider.PreviewRenameAsync(before, 5, "count", Stop));
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("delete")]
    [InlineData("overlap")]
    [InlineData("unexpected")]
    [InlineData("badRange")]
    [InlineData("grapheme")]
    public async Task Unsafe_or_partial_previews_are_rejected_as_a_whole(string kind)
    {
        using var peer = new Peer();
        peer.Header.Replace(default, peer.Header.End, "a\u0301 value;");
        var primary = new { range = Range(4, 9), newText = "count" };
        object[] secondary = kind switch
        {
            "overlap" => [primary, primary],
            "unexpected" => [new { range = Range(4, 9), newText = "other" }],
            "badRange" => [new { range = Range(4, 300), newText = "count" }],
            "grapheme" => [new { range = Range(1, 2), newText = "count" }],
            _ => [primary]
        };
        peer.Preview = kind == "delete" ? new { documentChanges = new object[] {
            new { textDocument = new { uri = peer.MainUri, version = 1 }, edits = new[] { primary } },
            new { kind = "delete", uri = peer.HeaderUri }
        } } : new { changes = new Dictionary<string, object[]> {
            [peer.MainUri] = [primary], [kind == "outside" ? "file:///outside.cpp" : peer.HeaderUri] = secondary
        } };
        await using var client = await peer.OpenAsync(Stop);
        Assert.Null(await client.GetLanguage(peer.Source).Rename!.PreviewRenameAsync(peer.Source.Snapshot, 5, "count", Stop));
    }

    [Fact]
    public async Task Concurrent_change_in_another_buffer_invalidates_an_unversioned_reply()
    {
        using var peer = new Peer { Delayed = true };
        peer.Preview = new { changes = new Dictionary<string, object[]>
            { [peer.MainUri] = [new { range = Range(4, 9), newText = "count" }] } };
        await using var client = await peer.OpenAsync(Stop);
        var task = client.GetLanguage(peer.Source).Rename!.PreviewRenameAsync(peer.Source.Snapshot, 5, "count", Stop);
        await peer.Request.Task.WaitAsync(TimeSpan.FromSeconds(2), Stop);
        peer.Header.Replace(default, default, " ");
        peer.Response.SetResult();
        Assert.Null(await task);
    }

    [Fact]
    public async Task Diagnostics_are_versioned_and_never_applied_to_other_buffers()
    {
        using var peer = new Peer();
        await using var client = await peer.OpenAsync(Stop);
        var reports = Assert.IsAssignableFrom<IVersionedDiagnostics>(client.GetLanguage(peer.Source).Analyzer);
        var ready = new TaskCompletionSource<TextSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        reports.DiagnosticsChanged += s => ready.TrySetResult(s);
        await peer.ReportAsync(0, "old");
        await peer.ReportAsync(null, "no version");
        await peer.ReportAsync(1, "current");
        Assert.Same(peer.Source.Snapshot, await ready.Task.WaitAsync(TimeSpan.FromSeconds(2), Stop));
        Assert.Equal("current", Assert.Single(reports.GetDiagnostics(peer.Source.Snapshot)).Message);
        Assert.True(reports.GetDiagnostics(peer.Header.Snapshot).IsDefault);
        peer.Source.Replace(default, default, " ");
        Assert.True(reports.GetDiagnostics(peer.Source.Snapshot).IsDefault);
    }

    [Fact]
    public async Task ExplicitEditModeTranslatesNumberedStopsAndLocalActionsOnly()
    {
        using var peer = new Peer { Extended = true };
        var import = new { range = Range(0, 0), newText = "static " };
        peer.Candidates = new object[]
        {
            new { label = "call", insertTextFormat = 2, insertText = "sum(${1:x}, ${2:y})$0",
                textEdit = new { range = Range(4, 9), newText = "sum(${1:x}, ${2:y})$0" }, additionalTextEdits = new[] { import } },
            new { label = "variable", insertTextFormat = 2, insertText = "$CLIPBOARD" },
            new { label = "overlap", additionalTextEdits = new[] { new { range = Range(3, 7), newText = "x" } } }
        };
        var edit = new { changes = new Dictionary<string, object> { [peer.MainUri] = new[] { import } } };
        peer.Actions = new object[]
        {
            new { title = "safe", kind = "quickfix", edit },
            new { title = "command", kind = "quickfix", edit, command = new { } },
            new { title = "other", kind = "quickfix", edit = new { changes = new Dictionary<string, object>
                { [peer.HeaderUri] = new[] { import } } } }
        };
        await using var client = await peer.OpenAsync(Stop);
        var language = client.GetLanguage(peer.Source);
        var request = new CompletionRequest(peer.Source.Snapshot, 5);
        var action = Assert.Single(await language.CodeActions!.GetActionsAsync(request.Snapshot, new(5, 0), Stop));
        var item = Assert.Single(await language.Completion!.CompleteAsync(request, Stop));
        using var view = new EditorSession(peer.Source);
        view.MoveTo(new(0, 5));
        Assert.True(request.TryApply(view, item));
        Assert.Equal("static int sum(x, y);", peer.Source.GetLine(0));
        Assert.Equal("x", view.SelectedText);
        Assert.True(view.MoveSnippet());
        Assert.Equal("y", view.SelectedText);
        Assert.False(action.TryApply(peer.Source));
        view.Undo();
        Assert.Equal("int total;", peer.Source.GetLine(0));
    }

    [Fact]
    public async Task Only_plain_text_completions_with_no_side_effects_are_exposed()
    {
        using var peer = new Peer();
        peer.Candidates = new object[] {
            new { label = "snippet", insertTextFormat = 2 }, new { label = "extra", additionalTextEdits = new[] { new { } } },
            new { label = "command", command = new { } }, new { label = "sum", textEdit = new { range = Range(4, 9), newText = "sum" } }
        };
        await using var client = await peer.OpenAsync(Stop);
        var result = await client.GetLanguage(peer.Source).Completion!.CompleteAsync(new(peer.Source.Snapshot, 5), Stop);
        Assert.Equal("sum", Assert.Single(result).InsertText);
    }

    [Fact]
    public async Task A_non_utf16_server_is_refused_before_sending_buffers()
    {
        using var peer = new Peer { Encoding = "utf-8" };
        await Assert.ThrowsAsync<NotSupportedException>(() => peer.OpenAsync(Stop));
    }

    [Fact]
    public async Task A_timeout_disconnects_without_mutating_the_document()
    {
        using var peer = new Peer { Delayed = true };
        await using var client = await peer.OpenAsync(Stop, TimeSpan.FromSeconds(1));
        var service = client.GetLanguage(peer.Source).Rename!;
        await Assert.ThrowsAsync<TimeoutException>(() =>
            service.PreviewRenameAsync(peer.Source.Snapshot, 5, "count", Stop).AsTask());
        Assert.False(client.IsConnected);
        Assert.False(peer.Source.CanUndo);
    }

    [Fact]
    public async Task Cancellation_releases_the_caller_and_a_late_reply_cannot_pollute_the_next_request()
    {
        using var peer = new Peer { Delayed = true };
        await using var client = await peer.OpenAsync(Stop);
        var language = client.GetLanguage(peer.Source);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Stop);
        var task = language.Rename!.PreviewRenameAsync(peer.Source.Snapshot, 5, "sum", cancellation.Token).AsTask();
        await peer.Request.Task.WaitAsync(TimeSpan.FromSeconds(2), Stop);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(1), Stop));
        peer.Response.TrySetResult();
        var targets = await language.Navigation!.GetTargetsAsync(peer.Source.Snapshot, 5, SymbolQuery.Definition, Stop);
        Assert.NotNull(targets!.ExternalDefinition);
        Assert.Empty(targets.References);
        Assert.True(client.IsConnected);
    }

    [Fact]
    public async Task Closed_sessions_are_inert_and_the_same_buffers_can_reconnect()
    {
        using var oldPeer = new Peer();
        var client = await oldPeer.OpenAsync(Stop);
        var language = client.GetLanguage(oldPeer.Source);
        await client.DisposeAsync();
        Assert.False(client.IsConnected);
        await client.DisposeAsync();
        oldPeer.Source.Replace(default, default, " ");
        Assert.Empty((await language.Analyzer!.AnalyzeAsync(oldPeer.Source.Snapshot, Stop)).Tokens);
        using var next = new Peer();
        await using var connected = await next.OpenAsync(Stop, source: oldPeer.Source);
        Assert.NotNull(connected.GetLanguage(oldPeer.Source).Completion);
    }

    [Theory]
    [InlineData("..\\outside.cpp")]
    [InlineData("../outside.cpp")]
    [InlineData("sub/../outside.cpp")]
    [InlineData("/outside.cpp")]
    public async Task Reject_non_workspace_paths_before_startup(string path)
    {
        var workspace = new LspWorkspace(AppContext.BaseDirectory, [new(path, "cpp", new())]);
        await Assert.ThrowsAsync<ArgumentException>(() => LspSession.ConnectAsync(workspace, Stream.Null, Stream.Null, Stop));
    }
}
