using System.Diagnostics;
using System.Globalization;
using EditorKit.Core;
using EditorKit.JavaScript;

if (args.Length != 1 || !int.TryParse(args[0], out int seconds) || seconds is < 1 or > 7200)
{
    Console.Error.WriteLine("Specify active seconds (1-7200). Idle verification takes another 30-40 seconds.");
    return 2;
}
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
using var lifetime = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + 120));
var token = lifetime.Token;
var retained = new Queue<(WeakReference Document, WeakReference Snapshot)>();
var times = new List<double>();
var watch = new Stopwatch();
int cycles = 0, cancelled = 0;
using var host = Process.GetCurrentProcess();
using (var service = new TypeScriptLanguageService(() => TypeScriptRuntime.CreateProvider()))
{
    var bodies = new[] { "name", "note" }.Select(name =>
        (TypeScriptBody)service.CreateFunctionBody(new([new("input." + name, "string") { Required = true }])).Analyzer!).ToArray();
    await Cycle();
    Sample("warm");
    watch.Start();
    long next = 60;
    while (watch.Elapsed.TotalSeconds < seconds)
    {
        var at = Stopwatch.GetTimestamp();
        await Cycle();
        times.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds);
        if (watch.Elapsed.TotalSeconds >= next && next < seconds)
        {
            Sample("active");
            next += 60;
        }
        await Task.Delay(75, token);
    }
    watch.Stop();
    Sample("end");
    await AwaitExit("idle");
    await Cycle();
    Sample("restart");

    async Task Cycle()
    {
        var index = cycles++ % 2;
        var body = bodies[index];
        var key = index == 0 ? "name" : "note";
        var other = index == 0 ? "note" : "name";
        var doc = new EditorDocument($"const text: string = input.{key};\r\nreturn {{text, revision: {cycles}}};");
        if (retained.Count >= 100) retained.Dequeue();
        var original = doc.Snapshot;
        var position = original.GetText().IndexOf(key, StringComparison.Ordinal);
        doc.ApplyEdits(original, new TextEdit(new(0, position), new(0, position + key.Length), other));
        // The provider sees a snapshot, not its owner. Either can outlive the other.
        retained.Enqueue((new(doc), new(doc.Snapshot)));
        var invalid = body.AnalyzeAsync(doc.Snapshot, token);
        if (cycles % 10 == 0)
        {
            // Cancel a competing request without discarding the active worker's frame.
            using var cancel = new CancellationTokenSource();
            var queued = body.AnalyzeAsync(original, cancel.Token);
            cancel.Cancel();
            try { await queued; }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { cancelled++; }
        }
        var issues = (await invalid).Diagnostics;
        if (!issues.Any(i => i.Code == "TS2339" && i.Span.Start == position))
            throw new InvalidOperationException("Missing field diagnostic or stale context.");
        doc.Undo();
        var valid = await body.AnalyzeAsync(doc.Snapshot, token);
        if (valid.Diagnostics.Length != 0 || doc.IsModified)
            throw new InvalidOperationException("Unexpected diagnostic or undo state.");
        var items = await body.CompleteAsync(new(doc.Snapshot, position), token);
        if (!items.Any(i => i.Label == key) || items.Any(i => i.Label == other))
            throw new InvalidOperationException("Completion belongs to a different body.");
        if (cycles % 20 == 0 && await body.InferAsync(doc.Snapshot, token) is not { Incomplete: false })
            throw new InvalidOperationException("Missing inferred schema.");
    }
}
await AwaitExit("dispose");
if (cycles > 10 && cancelled == 0) throw new InvalidOperationException("No cancellation observed.");
return 0;

void Sample(string phase)
{
    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
    var gc = GC.GetGCMemoryInfo();
    var live = retained.Count(r => r.Document.IsAlive);
    var snapshots = retained.Count(r => r.Snapshot.IsAlive);
    host.Refresh();
    var node = WorkerRss("node");
    var tsc = WorkerRss("tsc");
    if (node == 0 || tsc == 0)
        throw new InvalidOperationException($"Missing compiler process: node={node}, tsc={tsc} bytes.");
    times.Sort();
    var p95 = times.Count == 0 ? "n/a" : times[(int)Math.Ceiling(times.Count * .95) - 1].ToString("F2");
    times.Clear();
    const double mib = 1048576;
    Console.WriteLine($"{phase} seconds={watch.Elapsed.TotalSeconds:F1} cycles={cycles} cancelled={cancelled} " +
        $"live={live}/{retained.Count} snapshots={snapshots}/{retained.Count} " +
        $"managed={(gc.HeapSizeBytes - gc.FragmentedBytes)/mib:F1} " +
        $"host={host.WorkingSet64/mib:F1} node={node/mib:F1} tsc={tsc/mib:F1} cycleP95ms={p95}");
    if (live > 1 || snapshots > 1) throw new InvalidOperationException("Replaced documents or snapshots retained.");
}

async Task AwaitExit(string phase)
{
    var elapsed = Stopwatch.StartNew();
    if (phase == "idle") await Task.Delay(TimeSpan.FromSeconds(30), token);
    while (WorkerRss("node") != 0 || WorkerRss("tsc") != 0)
    {
        if (elapsed.Elapsed.TotalSeconds > 40) throw new InvalidOperationException("Workers still running after " + phase);
        await Task.Delay(250, token);
    }
    Console.WriteLine($"{phase}: workers gone after {elapsed.Elapsed.TotalSeconds:F2}s");
}

// Only the private executables in this probe's output directory count.
static long WorkerRss(string name)
{
    var target = Path.Combine(AppContext.BaseDirectory, "EditorKit-TypeScript", OperatingSystem.IsWindows() ? name + ".exe" : name);
    long bytes = 0;
    // On Linux the bundled Node can rename its main thread, which changes ProcessName.
    // A name is only a candidate; still require the executable in this probe's directory.
    var candidates = Process.GetProcessesByName(name).AsEnumerable();
    if (OperatingSystem.IsLinux() && name == "node")
        candidates = candidates.Concat(Process.GetProcessesByName("MainThread"));
    foreach (var process in candidates)
    {
        using (process)
        {
            try
            {
                if (string.Equals(process.MainModule?.FileName, target, OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    bytes += process.WorkingSet64;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }
    return bytes;
}
