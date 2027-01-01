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
        TypeScriptOutputProvider.ReadScript("TypeScriptHints.cjs") + "\n" +
        TypeScriptOutputProvider.ReadScript("TypeScriptEdits.cjs") + "\n" +
        TypeScriptOutputProvider.ReadScript("TypeScriptService.cjs"));
    private readonly TypeScriptWorker worker = CreateWorker(provider);

    private static TypeScriptWorker CreateWorker(Func<TypeScriptOutputProvider> provider)
    {
        var runtime = new Lazy<TypeScriptOutputProvider>(provider);
        return new(() =>
        {
            var env = runtime.Value;
            var start = env.StartInfo(Worker.Value);
            start.ArgumentList.Add("service");
            if (env.NativeCompiler is { } checker) start.ArgumentList.Add(checker);
            return (start, JsonSerializer.SerializeToUtf8Bytes(new { libraries = env.Libraries }));
        });
    }

    /// <summary>Bind immutable host declarations. Replace the language when the contract changes.
    /// This call does not start a process or access the file system.</summary>
    public EditorLanguage CreateFunctionBody(JavaScriptContext context, TypeScriptBodyOptions? options = null)
    {
        var body = new TypeScriptBody(this, context, options ?? new());
        var edits = new TypeScriptEdits(body);
        return new(body, body) { Signatures = body, Navigation = body, Rename = edits, CodeActions = edits };
    }

    internal Task<JsonElement> SendAsync(object? stamp, Func<bool, byte[]> encode, CancellationToken token) =>
        worker.SendAsync(stamp, encode, token);

    /// <summary>Cancel outstanding checks and release the private worker.</summary>
    public void Dispose() => worker.Dispose();
}
