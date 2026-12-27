using System.Diagnostics;
using AvaloniaEdit.Document;
using EditorKit.Core;
using EditorKit.Json;
using EditorKit.Markdown;

if (args.Contains("--selections"))
{
    foreach (int count in new[] { 1, 100, 1000, EditorSession.MaximumSelections })
        MeasureCarets(count);
    return;
}

static void MeasureCarets(int count)
{
    var doc = new EditorDocument(string.Concat(Enumerable.Repeat("const point = 0;\n", 100_000)));
    using var view = new EditorSession(doc);
    using var other = new EditorSession(doc);
    RunCaretSeries(count, view, other);
}

static void RunCaretSeries(int count, EditorSession view, EditorSession other)
{
    var doc = view.Document;
    int stride = doc.LineCount / count;
    view.SetSelections(Enumerable.Range(0, count)
        .Select(i => new EditorSelection(new TextPoint(i * stride, 6))).ToArray());
    other.SetSelections(Enumerable.Range(0, count)
        .Select(i => new EditorSelection(new TextPoint(i * stride, 11))).ToArray());
    Measure(count == 1 ? "1 caret" : $"{count:N0} carets", () =>
    {
        view.Insert("x");
        if (other.Caret.Column != 12 || view.Selections.Length != count)
            throw new InvalidOperationException("Missing edit or incorrect peer translation.");
        view.Undo();
        if (doc.IsModified || other.Caret.Column != 11 || view.Selections.Length != count)
            throw new InvalidOperationException("Undo lost ranges.");
    });
    long start = GC.GetTotalMemory(true);
    for (int i = 0; i < 160; i++)
    {
        if (i % 2 == 0) view.Insert("x");
        else view.Delete(backward: true);
    }
    long retained = GC.GetTotalMemory(true) - start;
    int depth = 0;
    while (doc.CanUndo)
    {
        view.Undo();
        depth++;
    }
    Console.WriteLine($"    After 160 alternating edits: {retained / 1048576d:F2} MiB heap delta; {depth} undo steps");
    GC.KeepAlive(other);
}

if (args.Contains("--injections"))
{
    MeasureInjections();
    return;
}

if (args.Contains("--language"))
{
    MeasureLanguage();
    return;
}

// No UI or rendering in this probe. Use identical ranges and check the final contents.
var corpus = new[]
{
    ("Small", string.Join('\n', Enumerable.Repeat(new string('a', 63), 32))),
    ("100k lines", string.Join('\n', Enumerable.Repeat(new string('b', 63), 100_000))),
    ("1 MiB line", new string('c', 1 << 20))
};

foreach (var (name, source) in corpus)
{
    var middle = source.Length / 2;
    var prefix = source.AsSpan(0, middle);
    var at = new TextPoint(prefix.Count('\n'), middle - prefix.LastIndexOf('\n') - 1);
    var after = at with { Column = at.Column + 1 };
    var editor = new EditorDocument(source);
    var baseline = new TextDocument(source);
    baseline.UndoStack.SizeLimit = 512;
    Console.WriteLine(name);
    Measure("EditorKit", () =>
    {
        editor.Replace(at, at, "x");
        editor.Replace(at, after, "");
    });
    Measure("AvaloniaEdit", () =>
    {
        baseline.Insert(middle, "x");
        baseline.Remove(middle, 1);
    });
    if (name == "100k lines")
    {
        Console.WriteLine("Newline near start");
        Measure("EditorKit", () =>
        {
            editor.Replace(default, default, "\n");
            editor.Replace(default, new(1, 0), "");
        });
        Measure("AvaloniaEdit", () =>
        {
            baseline.Insert(0, "\n");
            baseline.Remove(0, 1);
        });

        Console.WriteLine("Distributed edits (same length lines)");
        var points = Enumerable.Range(0, 110)
            .Select(i => new TextPoint(i * 8191 % 100_000, i % 63)).ToArray();
        var index = 0;
        Measure("EditorKit", () =>
        {
            var point = points[index++ % points.Length];
            editor.Replace(point, point, "x");
            editor.Replace(point, point with { Column = point.Column + 1 }, "");
        });
        var baselineIndex = 0;
        Measure("AvaloniaEdit", () =>
        {
            var point = points[baselineIndex++ % points.Length];
            var offset = point.Line * 64 + point.Column;
            baseline.Insert(offset, "x");
            baseline.Remove(offset, 1);
        });
    }
    if (editor.GetText() != source || baseline.Text != source)
        throw new InvalidOperationException("Unexpected document contents.");
}

Console.WriteLine("131,072 units, combining marks, includes cursor motion");
var unicode = string.Concat(Enumerable.Repeat("e\u0301", 65536));
var unicodeDocument = new EditorDocument(unicode);
using var session = new EditorSession(unicodeDocument);
session.MoveTo(new(0, unicode.Length / 2));
MeasureUnicode(session);
if (unicodeDocument.GetText() != unicode || session.Caret.Column != unicode.Length / 2)
    throw new InvalidOperationException("Incorrect Unicode edit.");

Console.WriteLine("100k lines, full-document indent, excluding undo");
var block = new EditorDocument(corpus[1].Item2);
using var blockView = new EditorSession(block);
var warm = new double[7];
for (int pass = 0; pass <= warm.Length; pass++)
{
    blockView.Select(default, block.End);
    long allocated = GC.GetAllocatedBytesForCurrentThread();
    long startTick = Stopwatch.GetTimestamp();
    blockView.Indent();
    var elapsed = Stopwatch.GetElapsedTime(startTick).TotalMilliseconds;
    long bytesAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
    if (pass == 0)
        Console.WriteLine($"EditorKit      first: {elapsed:N2} ms   {bytesAllocated / 1048576d:N2} MiB");
    else warm[pass - 1] = elapsed;
    if (block.Length != corpus[1].Item2.Length + 400_000) throw new InvalidOperationException("Incorrect indent.");
    block.Undo();
    if (block.CanUndo || block.GetText() != corpus[1].Item2)
        throw new InvalidOperationException("Incorrect block undo.");
}
Array.Sort(warm);
Console.WriteLine($"EditorKit      warm median: {warm[warm.Length / 2]:N2} ms");

static void MeasureInjections()
{
    var language = MarkdownLanguage.Create(("json", JsonLanguage.Create("""
        {"items":{"properties":{"mode":{"enum":["dark","day","dim"]}}}}
        """)));
    foreach (int count in new[] { 32, 8000 })
    {
        var doc = new EditorDocument("# Theme\n\n~~~json\n[\n" + string.Join(",\n", Enumerable.Repeat(
            "{\"name\":\"sample\",\"mode\":\"dark\"}", count)) + "\n]\n~~~\n");
        var start = new TextPoint(count + 3, 9);
        var end = start with { Column = start.Column + 1 };
        var offset = doc.Snapshot.GetOffset(new(start.Line, doc.GetLineLength(start.Line) - 5));
        Console.WriteLine($"Markdown / JSON: {count} objects, {doc.Length} UTF-16 units");
        Measure("edit+2A+C", () =>
        {
            doc.Replace(start, end, doc.Version % 2 == 0 ? "S" : "s");
            var snapshot = doc.Snapshot;
            var first = language.Analyzer!.AnalyzeAsync(snapshot, default).GetAwaiter().GetResult();
            var other = language.Analyzer.AnalyzeAsync(snapshot, default).GetAwaiter().GetResult();
            var items = language.Completion!.CompleteAsync(new(snapshot, offset), default).GetAwaiter().GetResult();
            if (first.Diagnostics.Length + other.Diagnostics.Length != 0 || first.Tokens.Length != count * 4 + 3 ||
                other.Tokens.Length != first.Tokens.Length || first.LanguageAt(offset) != "json" || items.Length != 3)
                throw new InvalidOperationException("Unexpected embedded output.");
        });
        Measure("same-revision", () =>
        {
            var items = language.Completion!.CompleteAsync(new(doc.Snapshot, offset), default).GetAwaiter().GetResult();
            if (items.Length != 3) throw new InvalidOperationException("Missing embedded suggestions.");
        });
    }
}

static void MeasureLanguage()
{
    // Synchronous local providers only. Each sample changes the revision, then
    // exercises the same provider instance from two views and a completion.
    var language = JsonLanguage.Create("""
        {"type":"array","items":{"type":"object","properties":{
          "name":{"type":"string"},"mode":{"type":"string","enum":["dark","day","dim"]}
        }}}
        """);
    foreach (int count in new[] { 32, 8000 })
    {
        var doc = new EditorDocument("[\n" + string.Join(",\n", Enumerable.Repeat(
            "{\"name\":\"sample\",\"mode\":\"dark\"}", count)) + "\n]");
        var start = new TextPoint(count, 9);
        var end = new TextPoint(count, 10);
        int offset = doc.Snapshot.GetOffset(new(count, doc.GetLineLength(count) - 5));
        Console.WriteLine($"JSON: {count} objects, {doc.Length} UTF-16 units");
        Measure("edit+2A+C", () =>
        {
            doc.Replace(start, end, doc.Version % 2 == 0 ? "S" : "s");
            var snapshot = doc.Snapshot;
            var a = language.Analyzer!.AnalyzeAsync(snapshot, default).GetAwaiter().GetResult();
            var b = language.Analyzer.AnalyzeAsync(snapshot, default).GetAwaiter().GetResult();
            var items = language.Completion!.CompleteAsync(new(snapshot, offset), default).GetAwaiter().GetResult();
            if (a.Diagnostics.Length + b.Diagnostics.Length != 0 || a.Tokens.Length != count * 4 ||
                b.Tokens.Length != a.Tokens.Length || items.Length != 3)
                throw new InvalidOperationException("Unexpected JSON output.");
        });
        Measure("same-revision", () =>
        {
            var items = language.Completion!.CompleteAsync(new(doc.Snapshot, offset), default).GetAwaiter().GetResult();
            if (items.Length != 3) throw new InvalidOperationException("Missing value suggestions.");
        });
        var middle = new TextPoint(count / 2, 9);
        Measure("insert/delete", () =>
        {
            doc.Replace(middle, middle, "x");
            if (!language.Analyzer!.AnalyzeAsync(doc.Snapshot, default).GetAwaiter().GetResult().Diagnostics.IsEmpty)
                throw new InvalidOperationException("Unexpected insert diagnostic.");
            doc.Replace(middle, middle with { Column = middle.Column + 1 }, "");
            if (!language.Analyzer.AnalyzeAsync(doc.Snapshot, default).GetAwaiter().GetResult().Diagnostics.IsEmpty)
                throw new InvalidOperationException("Unexpected delete diagnostic.");
        });
        Console.WriteLine($"Retained heap after forced GC: {GC.GetTotalMemory(true) / 1048576d:F2} MiB");
        GC.KeepAlive(doc);
        GC.KeepAlive(language);
    }
}

static void MeasureUnicode(EditorSession view) => Measure("EditorKit", () =>
{
    view.Insert("a");
    view.Delete(backward: true);
});

static void Measure(string name, Action pair)
{
    const int iterations = 100;
    for (var i = 0; i < 10; i++) pair();
    var timings = new double[iterations];
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < timings.Length; i++)
    {
        long start = Stopwatch.GetTimestamp();
        pair();
        timings[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
    }
    long bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / iterations;
    Array.Sort(timings);
    Console.WriteLine($"{name,-14} median {timings[49],9:N2} us   p95 {timings[94],9:N2} us   {bytes,10:N0} B/iteration");
}
