using System.Diagnostics;
using System.Text;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    // Probes only. Compare occupied bytes from the same kind of collection on each runtime.
    private static long RetainedHeapBytes()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
        var info = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        return info.HeapSizeBytes - info.FragmentedBytes;
    }

    internal async Task<int> RunLargeAsync(CancellationToken token)
    {
        try
        {
            ActivateSample(samples.Single(s => s.Name == "scratch.txt"));
            ViewA.Focus();
            await Task.Delay(400, token);
            foreach (int mib in new[] { 1, 10, 50 })
            {
                long baseline = await Task.Run(RetainedHeapBytes, token);
                var discarded = await MeasureLargeAsync(mib, baseline, token);
                await Task.Delay(120, token);
                await Task.Run(RetainedHeapBytes, token);
                Check(!discarded.IsAlive, "Large document still held after detaching both views");
            }
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
    }

    private async Task<WeakReference> MeasureLargeAsync(int mib, long baseline, CancellationToken token)
    {
        var (doc, open) = await Task.Run(() => CreateBuffer(mib, token), token);
        long documentHeap = await Task.Run(RetainedHeapBytes, token);
        long start = Stopwatch.GetTimestamp();
        ViewA.Document = ViewB.Document = doc;
        double first = await WaitForDraw(start, token);
        var input = new double[100];
        var draw = new double[input.Length];
        int peak = 0;
        for (int step = -5; step < input.Length; step++)
        {
            int row = (int)((step + 5L) * (doc.LineCount - 50) / (input.Length + 5));
            ViewA.ScrollToLine(row);
            ViewB.ScrollToLine(Math.Max(0, doc.LineCount - row - 50));
            ViewA.Select(new(row + 1, 6), new(row + 1, 6));
            start = Stopwatch.GetTimestamp();
            Type(ViewA, "x");
            double handler = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            double delay = await WaitForDraw(start, token);
            if (step >= 0) (input[step], draw[step]) = (handler, delay);
            peak = Math.Max(peak, ViewA.CachedLines + ViewB.CachedLines);
            Check(ViewA.PointAt(ViewA.CaretRect.Center) == ViewA.Caret, "Long file hit testing");
            ViewB.Undo();
            Check(!doc.IsModified, "Large file peer undo");
        }
        Check(peak is > 0 and < 200, "Large file viewport bounds");
        Array.Sort(input);
        Array.Sort(draw);
        long retained = await Task.Run(RetainedHeapBytes, token);
        using var process = Process.GetCurrentProcess();
        Console.WriteLine(FormattableString.Invariant(
            $"{mib}MiB lines={doc.LineCount} build={open:F2}ms attachDraw={first:F2}ms inputP95={input[94]:F3}ms drawP95={draw[94]:F2}ms over32={draw.Count(ms => ms > 32)} peakRows={peak} docDelta={(documentHeap - baseline) / 1048576d:F1}MiB heapDelta={(retained - baseline) / 1048576d:F1}MiB rss={process.WorkingSet64 / 1048576d:F1}MiB"));
        var reference = new WeakReference(doc);
        ViewA.Document = ViewB.Document = current.Document;
        return reference;
    }

    private async Task<double> WaitForDraw(long start, CancellationToken token)
    {
        while (ViewA.LastDrawTimestamp <= start)
        {
            if (Stopwatch.GetElapsedTime(start).TotalSeconds > 5)
                throw new TimeoutException("No editor render within five seconds.");
            await Task.Delay(1, token);
        }
        return Stopwatch.GetElapsedTime(start, ViewA.LastDrawTimestamp).TotalMilliseconds;
    }

    private static (EditorDocument Document, double Milliseconds) CreateBuffer(int mib, CancellationToken token)
    {
        string row = "record 000123  \u0410\u043b\u044c\u0444\u0430  \u6771\u4eac  \t price: 19.95";
        row += new string(' ', 127 - Encoding.UTF8.GetByteCount(row)) + "\n";
        int rows = mib * 8192;
        using var reader = new RepeatingReader(row, rows);
        long start = Stopwatch.GetTimestamp();
        var doc = EditorDocument.ReadFrom(reader, rows * row.Length, token);
        Check(doc.LineCount == rows + 1 && doc.Length == rows * row.Length, "Complete input");
        return (doc, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
    }

    private sealed class RepeatingReader(string row, int rows) : TextReader
    {
        private int position;

        public override int Read(Span<char> buffer)
        {
            int count = Math.Min(buffer.Length, rows * row.Length - position);
            var output = buffer[..count];
            while (!output.IsEmpty)
            {
                var part = row.AsSpan(position % row.Length);
                int length = Math.Min(part.Length, output.Length);
                part[..length].CopyTo(output);
                position += length;
                output = output[length..];
            }
            return count;
        }
    }
}
