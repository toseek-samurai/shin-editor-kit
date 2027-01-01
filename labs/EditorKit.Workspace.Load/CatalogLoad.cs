using System.Diagnostics;
using EditorKit.Core;
using EditorKit.Files;
using EditorKit.TypeScriptProjects;

internal static class CatalogLoad
{
    public static async Task RunAsync(CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("editorkit-catalog-");
        try
        {
            void Write(string path, string text) => File.WriteAllText(Path.Combine(root.FullName, path), text);
            Write("model.ts", "export const price = 1;");
            Write("view.tsx", "import {price} from './model'; export const amount: number = price;");
            for (int i = 0; i < 638; i++)
            {
                token.ThrowIfCancellationRequested();
                Write($"file{i}.ts", "import {price} from './model';\n" +
                    string.Concat(Enumerable.Range(0, 100).Select(n => $"export const value{n} = price + {i+n};\n")));
            }

            using var files = new FileProject(root.FullName);
            await files.RefreshAsync(token);
            var source = await files.OpenAsync("model.ts", token);
            var view = await files.OpenAsync("view.tsx", token);
            long baseline = GC.GetTotalMemory(true);
            var start = Stopwatch.GetTimestamp();
            using var catalog = await TypeScriptProject.LoadAsync(files, source.Path, token);
            catalog.Open(source.Path, source.Editor);
            var caller = catalog.Open(view.Path, view.Editor);

            async Task Check(bool mismatch)
            {
                var analysis = await caller.Language.Analyzer!.AnalyzeAsync(view.Editor.Snapshot, token);
                if (!analysis.HasDiagnosticReport || analysis.Diagnostics.Length != (mismatch ? 1 : 0) ||
                    mismatch && analysis.Diagnostics[0].Code != "TS2322")
                    throw new InvalidOperationException("Stale catalog result.");
            }

            await Check(false);
            Console.WriteLine($"catalog: {catalog.SourceCount} sources, {files.Buffers.Count} open, " +
                $"cold {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms, " +
                $"managed delta {(GC.GetTotalMemory(true)-baseline)/1048576d:F1} MiB");
            var times = new double[100];
            long warm = GC.GetTotalMemory(true);
            long allocation = GC.GetTotalAllocatedBytes();
            for (int i = 0; i < times.Length; i++)
            {
                var tick = Stopwatch.GetTimestamp();
                bool mismatch = i % 2 == 0;
                if (mismatch) source.Editor.Replace(default, source.Editor.End, "export const price = '1';");
                else source.Editor.Undo();
                await Check(mismatch);
                times[i] = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            }
            Array.Sort(times);
            Console.WriteLine($"catalog edit + dependent diagnostics: n={times.Length}, p50={times[49]:F1} ms, " +
                $"p95={times[94]:F1} ms, {(GC.GetTotalAllocatedBytes()-allocation)/times.Length:N0} B/op, " +
                $"managed drift {(GC.GetTotalMemory(true)-warm)/1048576d:F1} MiB");
        }
        finally { root.Delete(true); }
    }
}
