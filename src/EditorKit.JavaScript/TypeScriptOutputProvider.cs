using System.Diagnostics;
using System.Text.Json;
using Acornima;
using EditorKit.Core;

namespace EditorKit.JavaScript;

/// <summary>Optional, explicit analysis of an async function body. Never called by typing or completion.</summary>
public interface IJavaScriptOutputProvider
{
    /// <summary>Inspect one snapshot with host-supplied declarations. A null result is not a proposed schema.</summary>
    Task<JavaScriptOutput?> InferAsync(TextSnapshot source, JavaScriptContext context, CancellationToken cancellationToken);
}

/// <summary>
/// Run a trusted local Node executable and TypeScript compiler on demand. Both
/// absolute paths are chosen by the embedding application, never by the document.
/// A child process is not a sandbox. No language service, install or discovery runs on startup.
/// </summary>
public sealed class TypeScriptOutputProvider : IJavaScriptOutputProvider
{
    private const int MaxRequestBytes = 1024 * 1024;
    private const int MaxResponseBytes = 128 * 1024;
    private readonly string executable;
    private readonly string compiler;
    private readonly Dictionary<string, string> libraries = new(StringComparer.Ordinal);
    private static readonly Lazy<string> Worker = new(() => ReadScript("TypeScriptOutput.cjs"));
    internal static string ReadScript(string name)
    {
        using var source = typeof(TypeScriptOutputProvider).Assembly.GetManifestResourceStream(
            "EditorKit.JavaScript." + name) ?? throw new InvalidOperationException("Missing TypeScript worker.");
        using var reader = new StreamReader(source);
        return reader.ReadToEnd();
    }

    internal IReadOnlyDictionary<string, string> Libraries => libraries;
    internal string? NativeCompiler { get; init; }

    /// <summary>Use the path to node and to the compiler's lib/typescript.js, not a shell, project, or server.</summary>
    public TypeScriptOutputProvider(string nodeExecutable, string compilerModule)
        : this(nodeExecutable, compilerModule, new Dictionary<string, string>()) { }

    /// <summary>Add trusted declaration text by virtual relative .d.ts name. No paths
    /// are resolved from declarations or from the script. Ambient declarations can
    /// replace generic completion hints for the same root name.</summary>
    public TypeScriptOutputProvider(string nodeExecutable, string compilerModule,
        IReadOnlyDictionary<string, string> declarations)
    {
        executable = LocalFile(nodeExecutable);
        compiler = LocalFile(compilerModule);
        int available = MaxRequestBytes;
        foreach (var (path, text) in declarations)
        {
            if (libraries.Count >= 128 || path.Length > 256 || !path.EndsWith(".d.ts", StringComparison.Ordinal) ||
                path.StartsWith("lib/", StringComparison.Ordinal) || path.Split('/').Any(s => s is "" or "." or "..") ||
                path.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '-' or '.' or '_' or '@')) ||
                text.Length > available)
                throw new ArgumentException("Invalid virtual declaration file or budget exceeded.", nameof(declarations));
            available -= text.Length;
            libraries.Add(path, text);
        }
    }

    private static string LocalFile(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new ArgumentException("A trusted absolute file path is required.");
        return Path.GetFullPath(path);
    }

    /// <inheritdoc/>
    public async Task<JavaScriptOutput?> InferAsync(TextSnapshot source, JavaScriptContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (source.Length > FunctionBodyLanguage.MaxLength) return null;
        try
        {
            var parser = new Parser(new ParserOptions { AllowReturnOutsideFunction = true, AllowAwaitOutsideFunction = true });
            parser.ParseScript(source.GetText());
        }
        catch (ParseErrorException) { return null; }
        // Send declarations and source only, not expected output or runtime data.
        static object Field(JavaScriptMember value) =>
            new { value.Path, value.Type, value.Required, value.Key, value.AdditionalProperties };
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            source = source.GetText(),
            libraries,
            members = context.DeclaredMembers().Select(Field),
            functions = context.DeclaredFunctions().Select(f => new
                { f.Path, f.IsAsync, f.ReturnType, results = f.Results.Select(Field) })
        });
        if (data.Length > MaxRequestBytes) return null;
        var info = StartInfo(Worker.Value);
        return await RunAsync(info, data, cancellationToken).ConfigureAwait(false);
    }

    internal ProcessStartInfo StartInfo(string worker)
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
        info.ArgumentList.Add(worker);
        info.ArgumentList.Add(compiler);
        return info;
    }

    private static async Task<JavaScriptOutput?> RunAsync(ProcessStartInfo info, byte[] data, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var child = new Process();
        child.StartInfo = info;
        if (!child.Start()) return null;
        using var guard = timeout.Token.Register(static state => Stop((Process)state!), child);
        try
        {
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, timeout.Token);
            var response = ReadAsync(child.StandardOutput.BaseStream, timeout.Token);
            await child.StandardInput.BaseStream.WriteAsync(data, timeout.Token).ConfigureAwait(false);
            child.StandardInput.Close();
            await Task.WhenAll(child.WaitForExitAsync(timeout.Token), errors, response).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (child.ExitCode != 0 || await response.ConfigureAwait(false) is not { } result) return null;
            bool partial = result.GetProperty("incomplete").GetBoolean();
            return new(result.GetProperty("schema"), partial)
            {
                Gaps = partial ? InferenceGap.UnresolvedType : InferenceGap.None
            };
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or JsonException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            Stop(child);
            await child.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static void Stop(Process child)
    {
        try { if (!child.HasExited) child.Kill(); }
        catch (InvalidOperationException) { } // Already exited.
    }

    private static async Task<JsonElement?> ReadAsync(Stream stream, CancellationToken token)
    {
        var bytes = new byte[MaxResponseBytes + 1];
        int length = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, token).ConfigureAwait(false);
        if (length == 0 || length > MaxResponseBytes) return null;
        return JsonElement.Parse(bytes.AsSpan(0, length));
    }
}
