using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace EditorKit.JavaScript;

// One private process and one framed stream per trust boundary. Shared source
// keeps the standalone project lab independent of unreleased public APIs.
internal sealed class TypeScriptWorker(Func<(ProcessStartInfo Start, byte[] Init)> prepare) : IDisposable
{
    internal static ProcessStartInfo StartInfo(string executable, string compiler, string worker)
    {
        var info = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(compiler)!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        info.Environment.Clear();
        // Node on Windows needs the OS directory to initialize its random source.
        if (OperatingSystem.IsWindows())
            info.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        info.ArgumentList.Add("--max-old-space-size=256");
        info.ArgumentList.Add("--input-type=commonjs");
        info.ArgumentList.Add("--eval");
        info.ArgumentList.Add(StartupScript(worker));
        info.ArgumentList.Add(compiler);
        return info;
    }

    // Only assembly resources enter this argument. Keep the same bootstrap on all
    // platforms, leaving room for quoted Windows paths. Requests use stdin only.
    private static string StartupScript(string worker)
    {
        if (worker.Length < 20000) return worker;
        using var output = new MemoryStream();
        using (var zip = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
            zip.Write(Encoding.UTF8.GetBytes(worker));
        string payload = Convert.ToBase64String(output.GetBuffer(), 0, (int)output.Length);
        if (payload.Length > 24000) throw new InvalidOperationException("TypeScript helper exceeds launch budget.");
        return "const src=require('node:zlib').brotliDecompressSync(Buffer.from('" + payload +
            "','base64')).toString('utf8');require('node:vm').compileFunction(src,['require'])(require);";
    }

    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource shutdown = new();
    private Timer? idle;
    private Process? child;
    private long lastUse;
    private object? synchronized;

    // A stamp is an opaque identity, never a document or the serialized contents.
    // Compare and acknowledge under the same lock that owns the worker stream.
    internal Task<JsonElement> SendAsync(object? stamp, Func<bool, byte[]> encode, CancellationToken token) =>
        SendFramesAsync(stamp, previous => [encode(stamp == null || previous != stamp)], token);

    // Stage a bounded set of frames under one lease. Only the final reply acknowledges
    // a revision; a broken transfer must never be reused by the next request.
    internal async Task<JsonElement> SendFramesAsync(object? stamp, Func<object?, IReadOnlyList<byte[]>> encode, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (shutdown.IsCancellationRequested) return default;
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, token);
        try
        {
            await gate.WaitAsync(pending.Token).ConfigureAwait(false);
            try
            {
                pending.Token.ThrowIfCancellationRequested();
                var restart = child == null || child.HasExited;
                var frames = await Task.Run(() => encode(restart ? null : synchronized), pending.Token).ConfigureAwait(false);
                if (frames.Count is 0 or > 64 || frames.Any(f => f.Length > 1024 * 1024)) return default;
                // Drain a cancelled revision's frame before admitting another request.
                // A deadline or broken pipe discards the process and the entire connection.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    if (restart)
                    {
                        Stop();
                        var (start, init) = await Task.Run(prepare, pending.Token).ConfigureAwait(false);
                        if (init.Length > 1024 * 1024) return default;
                        start.StandardOutputEncoding = Encoding.UTF8;
                        child = Process.Start(start);
                        if (child == null) return default;
                        _ = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
                        if ((await ExchangeAsync(init, deadline.Token).ConfigureAwait(false)).ValueKind != JsonValueKind.True)
                            throw new InvalidDataException();
                    }
                    pending.Token.ThrowIfCancellationRequested();
                    for (int i = 0; i < frames.Count - 1; i++)
                    {
                        if ((await ExchangeAsync(frames[i], deadline.Token).ConfigureAwait(false)).ValueKind != JsonValueKind.True)
                            throw new InvalidDataException();
                        if (pending.IsCancellationRequested)
                        {
                            Stop();
                            pending.Token.ThrowIfCancellationRequested();
                        }
                    }
                    var result = await ExchangeAsync(frames[^1], deadline.Token).ConfigureAwait(false);
                    synchronized = result.ValueKind == JsonValueKind.Null ? null : stamp;
                    pending.Token.ThrowIfCancellationRequested();
                    return result;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                    or Win32Exception or JsonException or InvalidOperationException or PlatformNotSupportedException
                    || error is OperationCanceledException && deadline.IsCancellationRequested)
                {
                    Stop();
                    token.ThrowIfCancellationRequested();
                    return default;
                }
            }
            finally
            {
                lastUse = Environment.TickCount64;
                if (!shutdown.IsCancellationRequested && child != null)
                {
                    idle ??= new Timer(Idle);
                    idle.Change(30_000, Timeout.Infinite);
                }
                gate.Release();
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return default; }
    }

    private async Task<JsonElement> ExchangeAsync(byte[] request, CancellationToken deadline)
    {
        var process = child!;
        using var stop = deadline.Register(() => Kill(process));
        var input = process.StandardInput.BaseStream;
        await input.WriteAsync(request, deadline).ConfigureAwait(false);
        await input.WriteAsync("\n"u8.ToArray(), deadline).ConfigureAwait(false);
        await input.FlushAsync(deadline).ConfigureAwait(false);
        var line = await process.StandardOutput.ReadLineAsync(deadline).ConfigureAwait(false);
        if (line == null || line.Length > 1024 * 1024) throw new InvalidDataException();
        return JsonElement.Parse(line);
    }

    private void Idle(object? state)
    {
        if (!gate.Wait(0)) return;
        try
        {
            var delay = 30_000 - (Environment.TickCount64 - lastUse);
            if (delay > 0) idle?.Change((int)delay, Timeout.Infinite);
            else Stop();
        }
        finally { gate.Release(); }
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException)
        {
            // Closing the parent's stdio also ends the private compiler session.
            try { if (!process.HasExited) process.Kill(); }
            catch (InvalidOperationException) { }
        }
    }

    private void Stop()
    {
        synchronized = null;
        if (child == null) return;
        Kill(child);
        child.Dispose();
        child = null;
    }

    /// <summary>Cancel outstanding checks and release the private worker.</summary>
    public void Dispose()
    {
        shutdown.Cancel();
        gate.Wait();
        try
        {
            idle?.Dispose();
            idle = null;
            Stop();
        }
        finally { gate.Release(); }
    }
}
