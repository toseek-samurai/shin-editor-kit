using System.Collections.Immutable;
using EditorKit.Core;
using EditorKit.Shared;
using EditorKit.Workspace;
using TreeSitter;

namespace EditorKit.TreeSitter;

/// <summary>One lazy parser and one accepted tree per open document. Dispose with the buffer.</summary>
public sealed class SyntaxDocument : ILanguageAnalyzer, IDocumentSymbols, IDisposable
{
    private readonly EditorDocument document;
    private readonly string grammar;
    private readonly SemaphoreSlim worker = new(1);
    private readonly Lock lifetime = new();
    private Engine? idle;
    private volatile bool disposed;
    private volatile SyntaxReport? last;

    public static bool Supports(string extension) => Grammar(extension) != null;

    private static string? Grammar(string extension) => extension.ToLowerInvariant() switch
    {
        ".py" => "python", ".rs" => "rust", ".go" => "go",
        ".java" => "java", ".rb" => "ruby", ".cs" => "c-sharp",
        _ => null
    };

    public SyntaxDocument(EditorDocument document, string extension)
    {
        this.document = document ?? throw new ArgumentNullException(nameof(document));
        grammar = Grammar(extension) ?? throw new NotSupportedException("No bundled grammar for this extension.");
    }

    public ImmutableArray<DocumentSymbol> GetSymbols(TextSnapshot snapshot) =>
        last is { } result && result.Text == snapshot && snapshot == document.Snapshot ? result.Symbols : [];

    /// <summary>Counts the UTF-16 units replaced, not the amount of parser work or the number of changed nodes.</summary>
    public TextDelta? LastEdit => last is { } r && r.Text == document.Snapshot ? r.Edit : null;
    public int ReusedBlocks => last is { } r && r.Text == document.Snapshot ? r.Reused : 0;

    public async ValueTask<LanguageAnalysis> AnalyzeAsync(TextSnapshot snapshot, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
        Engine? engine = null;
        try
        {
            lock (lifetime)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (snapshot != document.Snapshot) return Unavailable;
                if (last is { } hit && hit.Text == snapshot) return hit.Analysis;
                engine = idle;
                idle = null;
            }
            if (snapshot.Length > 262_144 || snapshot.LineCount > 10_000 || snapshot.LongestLine > 16_384)
            {
                engine?.Dispose();
                engine = null;
                last = null;
                return new()
                {
                    HasDiagnosticReport = false,
                    Diagnostics = [new(default, "Document exceeds syntax limits.", DiagnosticSeverity.Information)
                        { Code = "syntax.limit" }]
                };
            }

            engine ??= new(grammar);
            var next = engine.Analyze(snapshot, cancellationToken);
            lock (lifetime)
            {
                if (disposed || snapshot != document.Snapshot) return Unavailable;
                last = next;
                return next.Analysis;
            }
        }
        finally
        {
            lock (lifetime)
            {
                if (engine != null && !disposed)
                {
                    idle = engine;
                    engine = null;
                }
            }
            engine?.Dispose();
            worker.Release();
        }
    }

    private static readonly LanguageAnalysis Unavailable = new() { HasDiagnosticReport = false };

    public void Dispose()
    {
        // A running worker returns its own lease. Never block the UI on the native call.
        Engine? release;
        lock (lifetime)
        {
            disposed = true;
            last = null;
            release = idle;
            idle = null;
        }
        release?.Dispose();
    }

    private sealed class Engine : IDisposable
    {
        private readonly Language language;
        private readonly string grammar;
        private readonly Parser parser;
        private readonly SyntaxProjection projection = new();
        private Tree? tree;
        private SyntaxReport? previous;

        public Engine(string grammar)
        {
            this.grammar = grammar;
            language = new(grammar);
            try { parser = new(language); }
            catch { language.Dispose(); throw; }
        }

        public SyntaxReport Analyze(TextSnapshot text, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            string source = text.GetText();
            TextDelta? delta = null;
            using var reuse = tree?.Copy();
            if (reuse != null)
            {
                var edit = SnapshotSplice.Between(previous!.Text, text, token);
                delta = new(edit.Start, edit.OldEnd - edit.Start, edit.Start, edit.NewEnd - edit.Start);
                reuse.Edit(new Edit
                {
                    StartIndex = edit.Start, OldEndIndex = edit.OldEnd, NewEndIndex = edit.NewEnd,
                    StartPosition = Position(source, edit.Start),
                    OldEndPosition = Position(tree!.Source, edit.OldEnd),
                    NewEndPosition = Position(source, edit.NewEnd)
                });
            }
            token.ThrowIfCancellationRequested();
            var parsed = parser.Parse(source, reuse) ?? throw new InvalidDataException("Tree-sitter could not parse the buffer.");
            try
            {
                var changes = reuse?.GetChangedRanges(parsed);
                using var ranges = changes as IDisposable;
                var report = projection.Project(parsed, text, delta, previous, changes, token);
                if (report.Analysis.Diagnostics.Length > 0)
                    report = SyntaxRecovery.Verify(parser, grammar, source, report, token);
                token.ThrowIfCancellationRequested();
                tree?.Dispose();
                tree = parsed;
                previous = report;
                return report;
            }
            catch { parsed.Dispose(); throw; }
        }

        // The binding converts UTF-16 units to bytes. Only LF advances a native row;
        // the editor also recognizes lone CR, so TextPoint cannot be copied here.
        private static Point Position(string source, int offset)
        {
            var before = source.AsSpan(0, offset);
            return new(before.Count('\n'), offset - before.LastIndexOf('\n') - 1);
        }

        public void Dispose()
        {
            tree?.Dispose();
            parser.Dispose();
            language.Dispose();
        }
    }
}
