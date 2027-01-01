using System.Diagnostics;
using System.Runtime.CompilerServices;
using EditorKit.Core;
using EditorKit.TreeSitter;
using EditorKit.TypeScriptProjects;
using EditorKit.Workspace;

const int count = 2048, declarations = 64;
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = timeout.Token;
ExerciseSyntax(token);
var weak = ExerciseWorkspace(token);
GC.Collect();
GC.WaitForPendingFinalizers();
GC.Collect();
if (weak.Any(w => w.TryGetTarget(out _))) throw new InvalidOperationException("Closed document retained.");
Console.WriteLine($"closed buffers collected: {weak.Length}/{weak.Length}");
await ExerciseCompiler(token);
await CatalogLoad.RunAsync(token);

[MethodImpl(MethodImplOptions.NoInlining)]
static WeakReference<EditorDocument>[] ExerciseWorkspace(CancellationToken token)
{
    using var project = new EditorWorkspace();
    var docs = new WorkspaceDocument[count];
    long baseline = GC.GetTotalMemory(true);
    var clock = Stopwatch.StartNew();
    for (int i = 0; i < count; i++)
    {
        token.ThrowIfCancellationRequested();
        var uri = new Uri($"mem://project/part{i:D4}.ts");
        var names = Enumerable.Range(0, declarations).Select(j => $"item{i:D4}_{j:D2}").ToArray();
        var doc = docs[i] = project.Open(uri, new EditorDocument(string.Join('\n', names) + "\nitem0000_00"),
            _ => project.Symbols.Attach(uri, new(), name => name.Length > 0));
        var symbols = names.Select((name, j) => new SymbolOccurrence(new("lab","const",name),
            new(j * 12, 11), true));
        if (i > 0 && i < 64) symbols = symbols.Append(new(new("lab","const","item0000_00"), new(declarations * 12,11),false));
        if (!doc.TryIndex(doc.Capture(), symbols)) throw new InvalidOperationException();
    }
    clock.Stop();
    Console.WriteLine($"index: {count} files, {count * declarations} declarations, {clock.ElapsedMilliseconds} ms, retained {(GC.GetTotalMemory(true) - baseline)/1048576d:F1} MiB");
    var first = docs[0];
    var snapshot = first.Buffer.Snapshot;
    Measure("symbol search", 24, () =>
    {
        if (project.Symbols.Declarations("item1937_24")[0].Name != "item1937_24") throw new InvalidOperationException();
    });
    Measure("broad prefix", 24, () =>
    {
        var hits = project.Symbols.Declarations("item");
        if (hits.Length != 80 || hits[0].Name != "item0000_00" || hits[^1].Name != "item0001_15")
            throw new InvalidOperationException("Unstable ranking.");
    });
    Measure("references", 100, () =>
    {
        var refs = first.Language.Navigation!.GetTargetsAsync(snapshot, 2, token).GetAwaiter().GetResult();
        if (refs?.ExternalReferences.Length != 63) throw new InvalidOperationException();
    });
    var rename = first.Language.Rename!.PreviewRenameAsync(snapshot, 2, "freshValue", token).GetAwaiter().GetResult()!;
    if (rename.Documents.Length != 64 || !project.TryApplyRename(rename)) throw new InvalidOperationException("Partial batch.");
    Measure("64-file undo + redo", 100, () =>
    {
        if (first.Buffer.Undo() == null || docs[63].Buffer.Redo() == null) throw new InvalidOperationException("History mismatch.");
    });
    for (int round = 0; round < 2000; round++)
    {
        token.ThrowIfCancellationRequested();
        var doc = docs[64 + round % 256];
        var prior = doc.Capture();
        doc.Buffer.Replace(default, default, " ");
        if (doc.TryIndex(prior, [])) throw new InvalidOperationException("Stale index accepted.");
        doc.Buffer.Undo();
    }
    var peers = docs.Select(d => new WeakReference<EditorDocument>(d.Buffer)).ToArray();
    foreach (var doc in docs) project.Close(doc.Uri);
    if (project.Symbols.Declarations("").Length != 0) throw new InvalidOperationException("Stale search.");
    return peers;
}

static void Measure(string name, int samples, Action operation)
{
    for (int i = 0; i < 3; i++) operation();
    var times = new double[samples];
    long start = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < samples; i++)
    {
        var begin = Stopwatch.GetTimestamp();
        operation();
        times[i] = Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
    }
    long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
    Array.Sort(times);
    Console.WriteLine($"{name}: n={samples}, p50={times[samples/2]:F3} ms, p95={times[(int)Math.Ceiling(samples*.95)-1]:F3} ms, {allocated/samples:N0} B/op");
}

static void ExerciseSyntax(CancellationToken token)
{
    const int methods = 1000;
    var text = string.Concat(Enumerable.Range(0, methods).Select(i =>
        $"def discount_{i:D4}(price):\n    tax = price * 0.05\n    return price - tax\n\n"));
    var doc = new EditorDocument(text);
    using var syntax = new SyntaxDocument(doc, ".py");
    LanguageAnalysis Parse(SyntaxDocument parser) =>
        parser.AnalyzeAsync(doc.Snapshot, token).GetAwaiter().GetResult();

    Measure($"Python full ({doc.Length} units)", 12, () =>
    {
        using var fresh = new SyntaxDocument(doc, ".py");
        if (Parse(fresh).Diagnostics.Length != 0) throw new InvalidOperationException("Bad cold parse.");
    });
    var initial = Parse(syntax);
    int sequence = 0;
    Measure("Python incremental", 96, () =>
    {
        int line = 4 * ((sequence++ * 73) % methods) + 1;
        int col = doc.GetLineLength(line);
        doc.Replace(new(line, col - 1), new(line, col), "6");
        var result = Parse(syntax);
        if (syntax.LastEdit is not { NewLength: 1, OldLength: 1 } || !result.Diagnostics.IsEmpty ||
            result.Tokens.Length != initial.Tokens.Length)
            throw new InvalidOperationException("Non-local edit or invalid tree.");
    });
    using var final = new SyntaxDocument(doc, ".py");
    var actual = Parse(syntax);
    Console.WriteLine($"Python projected blocks reused on last edit: {syntax.ReusedBlocks}");
    var expected = Parse(final);
    if (!actual.Tokens.SequenceEqual(expected.Tokens) || !actual.Folds.SequenceEqual(expected.Folds) ||
        !syntax.GetSymbols(doc.Snapshot).SequenceEqual(final.GetSymbols(doc.Snapshot)))
        throw new InvalidOperationException("Incremental syntax drift.");
}

static async Task ExerciseCompiler(CancellationToken token)
{
    using var project = new TypeScriptProject();
    var root = project.Open("model.ts", new("export interface Model { amount: number }"));
    int units = root.Buffer.Length;
    for (int i = 1; i < 64; i++)
    {
        var source = "import type {Model} from './model';\n" + string.Join('\n',
            Enumerable.Range(0, 48).Select(n => $"export const field{n:D2} = (p:Model) => p.amount + {n};"));
        project.Open($"d{i}.ts", new(source));
        units += source.Length;
    }
    var graph = await project.DependenciesAsync(token);
    if (graph?.Graph.UsedBy(root.Uri).Count != 63) throw new InvalidOperationException("Compiler graph missing.");
    var clock = Stopwatch.StartNew();
    var symbols = await project.SymbolsAsync(token);
    if (symbols.Length < 3000) throw new InvalidOperationException("Compiler search lost symbols.");
    Console.WriteLine($"TS: 64 files, {units} UTF-16 units, {symbols.Length} symbols in {clock.ElapsedMilliseconds} ms");
    var start = root.Buffer.GetText().IndexOf("amount", StringComparison.Ordinal);
    var plan = await root.Language.Rename!.PreviewRenameAsync(root.Buffer.Snapshot,start,"total",token);
    if (plan != null) throw new InvalidOperationException("Expected refusal, never a truncated rename exceeding 2048 edits.");
    for (int i = 0; i < 16; i++)
    {
        root.Buffer.Replace(default, default, " ");
        if (await project.DependenciesAsync(token) is not { Imports.Length: 63 }) throw new InvalidOperationException();
        root.Buffer.Undo();
    }
    Console.WriteLine("TS: oversized rename refused; 16 project invalidation cycles passed.");
}
