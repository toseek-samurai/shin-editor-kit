using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.JavaScript;

/// <summary>
/// A lazily started TypeScript language service for async function bodies. Share per trust
/// boundary. The worker processes one revision at a time, and exits after idle or disposal.
/// This is static analysis: user code is never executed. Supply only a trusted compiler.
/// </summary>
public sealed class TypeScriptLanguageService(Func<TypeScriptOutputProvider> provider) : IDisposable
{
    private static readonly Lazy<string> Worker = new(() =>
        TypeScriptOutputProvider.ReadScript("TypeScriptOutput.cjs") + "\n" +
        TypeScriptOutputProvider.ReadScript("TypeScriptNative.cjs") + "\n" +
        TypeScriptOutputProvider.ReadScript("TypeScriptRules.cjs") + "\n" +
        TypeScriptOutputProvider.ReadScript("TypeScriptService.cjs"));
    private readonly Lazy<TypeScriptOutputProvider> runtime = new(provider);
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource shutdown = new();
    private Timer? idle;
    private Process? child;
    private long lastUse;

    /// <summary>Bind immutable host declarations. Replace the language when the contract changes.
    /// This call does not start a process or access the file system.</summary>
    public EditorLanguage CreateFunctionBody(JavaScriptContext context, TypeScriptBodyOptions? options = null)
    {
        var body = new TypeScriptBody(this, context, options ?? new());
        return new(body, body) { Signatures = body, Navigation = body };
    }

    internal async Task<JsonElement> SendAsync(Func<byte[]> encode, CancellationToken token)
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
                var request = await Task.Run(encode, pending.Token).ConfigureAwait(false);
                if (request.Length > 1024 * 1024) return default;
                // Drain a cancelled revision's frame before admitting another request.
                // A deadline or broken pipe discards the process and the entire connection.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    if (child == null || child.HasExited)
                    {
                        Stop();
                        var env = await Task.Run(() => runtime.Value, pending.Token).ConfigureAwait(false);
                        var start = env.StartInfo(Worker.Value);
                        start.ArgumentList.Add("service");
                        if (env.NativeCompiler is { } checker) start.ArgumentList.Add(checker);
                        start.StandardOutputEncoding = Encoding.UTF8;
                        child = Process.Start(start);
                        if (child == null) return default;
                        _ = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
                        var init = JsonSerializer.SerializeToUtf8Bytes(new { libraries = env.Libraries });
                        if ((await ExchangeAsync(init, deadline.Token).ConfigureAwait(false)).ValueKind != JsonValueKind.True)
                            throw new InvalidDataException();
                    }
                    pending.Token.ThrowIfCancellationRequested();
                    var result = await ExchangeAsync(request, deadline.Token).ConfigureAwait(false);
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
