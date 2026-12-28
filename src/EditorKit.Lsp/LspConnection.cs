using System.Diagnostics;
using System.Text.Json;
using StreamJsonRpc;

namespace EditorKit.Lsp;

// Owns process lifetime and RPC streams. Only versioned diagnostics are consumed.
internal sealed class LspConnection : IAsyncDisposable
{
    private readonly JsonRpc rpc;
    private readonly Process? process;
    private readonly Task stderr = Task.CompletedTask;
    private Task? outstanding;

    internal LspConnection(Stream toServer, Stream fromServer, Process? process = null)
    {
        this.process = process;
        if (process is not null)
            stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        var handler = new HeaderDelimitedMessageHandler(toServer, fromServer, new SystemTextJsonFormatter());
        rpc = new JsonRpc(handler);
    }

    internal void Listen(Action<string, JsonElement, int?> diagnostics)
    {
        rpc.AddLocalRpcMethod("textDocument/publishDiagnostics", diagnostics);
        rpc.StartListening();
    }

    public static LspConnection Launch(string root, string executable, IReadOnlyList<string> arguments)
    {
        if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable))
            throw new ArgumentException("Specify an absolute path to an installed, trusted server.", nameof(executable));
        var options = new ProcessStartInfo(executable)
        {
            WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in arguments) options.ArgumentList.Add(arg);
        options.Environment.Clear();
        foreach (var key in new[] { "PATH", "HOME", "LANG", "LC_ALL", "TMPDIR", "TEMP", "TMP", "SystemRoot", "USERPROFILE" })
            if (Environment.GetEnvironmentVariable(key) is { } value) options.Environment[key] = value;
        var child = Process.Start(options) ?? throw new InvalidOperationException("Unable to start language server.");
        try { return new(child.StandardInput.BaseStream, child.StandardOutput.BaseStream, child); }
        catch
        {
            Stop(child);
            throw;
        }
    }

    public bool IsConnected => !rpc.Completion.IsCompleted && process is not { HasExited: true };

    public async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken token)
    {
        var request = rpc.InvokeWithParameterObjectAsync<JsonElement>(method, parameters, token);
        outstanding = request;
        try { return await request.WaitAsync(token).ConfigureAwait(false); }
        finally { if (request.IsCompleted) outstanding = null; }
    }

    // Local cancellation need not mean the peer has answered $/cancelRequest.
    // Never queue an unbounded series of abandoned requests on a slow peer.
    public async Task DrainAsync(CancellationToken token)
    {
        if (outstanding is not { } pending) return;
        try { await pending.WaitAsync(token).ConfigureAwait(false); }
        catch (Exception) when (pending.IsCompleted && !token.IsCancellationRequested) { }
        finally { if (pending.IsCompleted) outstanding = null; }
    }

    public Task NotifyAsync(string method, object parameters, CancellationToken token) =>
        rpc.NotifyWithParameterObjectAsync(method, parameters).WaitAsync(token);

    public async Task ShutdownAsync(CancellationToken token)
    {
        await rpc.InvokeAsync("shutdown").WaitAsync(token).ConfigureAwait(false);
        await rpc.NotifyAsync("exit").WaitAsync(token).ConfigureAwait(false);
        if (process is not null) await process.WaitForExitAsync(token).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        rpc.Dispose();
        if (process is not null)
        {
            Stop(process);
            try { await stderr.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or TimeoutException) { }
        }
    }

    private static void Stop(Process child)
    {
        try
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            child.WaitForExit(1000);
        }
        catch (InvalidOperationException) { } // Already exited between the check and Kill.
        finally { child.Dispose(); }
    }
}
