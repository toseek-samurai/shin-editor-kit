using System.Diagnostics;
using Avalonia.Input.TextInput;
using Avalonia.Threading;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    // Timed native workload. Do not move the system pointer, use the clipboard,
    // activate another process or include any user document in the measurements.
    internal async Task<int> RunSoakAsync(TimeSpan duration, CancellationToken cancellation)
    {
        var discarded = new List<WeakReference>();
        int peakLayouts = 0;
        var costs = new List<double>();
        var watch = new Stopwatch();
        try
        {
            await Task.Delay(300, cancellation);
            for (int i = 0; i < 3; i++) await Cycle(i);
            costs.Clear();
            discarded.Clear();
            int cycles = 0;
            await Report("warm", cycles);
            watch.Start();
            var next = TimeSpan.FromSeconds(60);
            do
            {
                await Cycle(cycles);
                cycles++;
                if (watch.Elapsed >= next && duration - watch.Elapsed > TimeSpan.FromSeconds(5))
                {
                    await Report("sample", cycles);
                    next += TimeSpan.FromSeconds(60);
                }
            } while (watch.Elapsed < duration);
            await Report("end", cycles);
            Console.WriteLine("EditorKit endurance smoke passed.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }

        async Task Cycle(int cycle)
        {
            cancellation.ThrowIfCancellationRequested();
            ActivateSample(samples[4]);
            var large = current.Document;
            ViewA.Focus();
            ViewA.FontSize = 12 + cycle % 5;
            for (int i = 0; i < 12; i++)
            {
                int line = (cycle * 719 + i * 7109) % 99_900;
                ViewA.ScrollToLine(line);
                ViewB.ScrollToLine(99_900 - line);
                await Pause();
                Check(Math.Abs(ViewA.FirstVisibleLine - line) <= 1, "Independent scroll");
                var p = new TextPoint(line + 1, 3);
                ViewA.Select(p, p);
                long start = Stopwatch.GetTimestamp();
                Type(ViewA, "x");
                costs.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                ViewB.Undo();
                Check(!large.IsModified && ViewA.PointAt(ViewA.CaretRect.Center) == ViewA.Caret, "Caret after peer undo");
            }

            ActivateSample(samples[1]);
            ViewA.Focus();
            var doc = current.Document;
            var original = doc.GetText();
            var point = new TextPoint(1, 3);
            ViewA.Select(point, point);
            TogglePin();
            var request = new TextInputMethodClientRequestedEventArgs
                { RoutedEvent = TextInputMethodClientRequestedEvent };
            ViewA.RaiseEvent(request);
            var client = request.Client ?? throw new InvalidOperationException("Missing IME client");
            client.SetPreeditText("\u65e5\u672c", 1);
            await Pause();
            Type(ViewA, "\u65e5");
            await Until(() => ViewA.Analysis is not null, "Wait for the current language revision");
            Check(ViewB.Document!.GetText() == original && doc.IsModified, "Pinned view changed");
            ViewA.Undo();
            TogglePin();
            Check(doc.GetText() == original && !doc.IsModified, "Composed text remained after Undo");

            ActivateSample(samples[5]);
            ViewA.Select(current.Document.End, current.Document.End);
            await Pause();
            Check(ViewA.PointAt(ViewA.CaretRect.Center) == ViewA.Caret, "Long-line hit testing");
            if (discarded.Count < 100) discarded.Add(ReplaceBuffer());
            await Pause();
        }

        WeakReference ReplaceBuffer()
        {
            var temporary = new EditorDocument(new string('z', 64 * 1024));
            var reference = new WeakReference(temporary);
            ViewB.Document = temporary;
            ViewB.Document = current.Document;
            return reference;
        }

        async Task Pause()
        {
            await Task.Delay(32, cancellation);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            peakLayouts = Math.Max(peakLayouts, ViewA.CachedLines + ViewB.CachedLines);
            Check(peakLayouts < 200, "Viewport caches grew unexpectedly");
        }

        async Task Report(string phase, int cycles)
        {
            long managed = await Task.Run(() => GC.GetTotalMemory(true), cancellation);
            using var process = Process.GetCurrentProcess();
            int edits = costs.Count + cycles; // Each cycle also commits one IME edit.
            int alive = discarded.Count(d => d.IsAlive);
            var sorted = costs.Order().ToArray();
            double p95 = sorted.Length == 0 ? 0 : sorted[(int)Math.Ceiling(.95 * sorted.Length) - 1];
            Console.WriteLine(FormattableString.Invariant(
                $"{phase} t={watch.Elapsed.TotalSeconds:F1}s cycles={cycles} edits={edits} inputP95={p95:F3}ms peakRows={peakLayouts} retained={alive}/{discarded.Count} managed={managed / 1048576d:F1}MiB rss={process.WorkingSet64 / 1048576d:F1}MiB"));
            Check(alive <= 1, "Old documents retained by the reattached view");
        }
    }
}
