using System.Collections.Immutable;
using EditorKit.Core;

namespace EditorKit.Tests;

public class DiagnosticIndexTests
{
    private static Diagnostic Problem(int start, int length, string text = "Issue",
        DiagnosticSeverity severity = DiagnosticSeverity.Error) => new(new(start, length), text, severity);

    [Fact]
    public void Host_findings_belong_to_one_snapshot_and_keep_provider_fixes()
    {
        var snapshot = new EditorDocument("one two").Snapshot;
        var original = Problem(4, 3, "Local") with { Fix = new QuickFix("Fix", snapshot) };
        var first = Problem(0, 3, "Host");
        var language = new EditorLanguage { AdditionalDiagnostics = new(snapshot, [first, Problem(4, 1, "Local")]) };
        var token = TestContext.Current.CancellationToken;
        var merged = language.IndexDiagnostics(snapshot, [original], token)!;
        Assert.Equal([first, original], merged.Items.ToArray());
        Assert.Same(original, merged.At(5));
        Assert.Same(language.AdditionalDiagnostics, language.IndexDiagnostics(snapshot, [], token));
        Assert.Null(language.IndexDiagnostics(new EditorDocument("one two").Snapshot, [], token));
        Assert.Null(language.HighlightOnly().AdditionalDiagnostics);
    }

    [Fact]
    public void Preserves_provider_order_at_ties_and_excludes_invalid_entries()
    {
        var doc = new EditorDocument("aa\r\nbb");
        var first = Problem(1, 1, "First", DiagnosticSeverity.Warning);
        var second = Problem(1, 0, "Second");
        var eof = Problem(6, 0);
        var index = new DiagnosticIndex(doc.Snapshot,
            [eof, Problem(int.MaxValue, 10), first, Problem(-1, 0), Problem(2, -1), second, Problem(0, 0, "")]);
        Assert.Equal([first, second, eof], index.Items.ToArray());
        Assert.Equal(DiagnosticSeverity.Error, index.HighestSeverity);
        Assert.Same(first, index.At(1));
        Assert.Null(index.At(2));
        Assert.Same(eof, index.At(6));
        Assert.Null(index.At(7));
        Assert.Equal((0, 2, 1), index.OnLine(0));
        Assert.Equal((2, 1, 2), index.OnLine(1));
        doc.Replace(default, doc.End, "");
        Assert.NotSame(doc.Snapshot, index.Snapshot);
        Assert.Equal((2, 1, 2), index.OnLine(1));
    }

    [Fact]
    public void Each_problem_has_one_home_line_even_for_CRLF_crossings_and_an_empty_final_line()
    {
        var doc = new EditorDocument("a\r\nb\n\n");
        var index = new DiagnosticIndex(doc.Snapshot, [Problem(0, 4), Problem(1, 0), Problem(3, 1), Problem(6, 0)]);
        Assert.Equal((0, 2, 0), index.OnLine(0));
        Assert.Equal((2, 1, 2), index.OnLine(1));
        Assert.Equal((3, 0, -1), index.OnLine(2));
        Assert.Equal((3, 1, 3), index.OnLine(3));
        Assert.Equal(0, index.FirstCandidate(3));
        Assert.Equal(3, index.FirstCandidate(4));
        Assert.Null(index.At(5));
    }

    [Fact]
    public void Forward_and_backward_navigation_visits_every_tie_and_wraps()
    {
        var snapshot = new EditorDocument("abcdef").Snapshot;
        var index = new DiagnosticIndex(snapshot, [Problem(1, 1), Problem(1, 0), Problem(3, 2)]);
        Assert.Equal(0, index.Navigate(1));
        Assert.Equal(1, index.Navigate(1, currentIndex: 0));
        Assert.Equal(2, index.Navigate(1, currentIndex: 1));
        Assert.Equal(0, index.Navigate(3, currentIndex: 2));
        Assert.Equal(2, index.Navigate(1, backwards: true, currentIndex: 0));
        Assert.Equal(1, index.Navigate(3, backwards: true));
        Assert.Equal(0, index.Navigate(1, backwards: true, currentIndex: 1));
        Assert.Equal(0, index.Navigate(6));
        var empty = new DiagnosticIndex(snapshot, default);
        Assert.Null(empty.HighestSeverity);
        Assert.Equal(-1, empty.Navigate(0));
        Assert.Null(empty.At(0));
        Assert.Equal((0, 0, -1), empty.OnLine(0));
    }

    [Fact]
    public void Indexed_lookup_agrees_with_linear_reference_for_overlapping_ranges()
    {
        const int length = 1024;
        var snapshot = new EditorDocument(new string('a', length)).Snapshot;
        var random = new Random(2203);
        for (int round = 0; round < 12; round++)
        {
            var items = Enumerable.Range(0, 75).Select(i =>
            {
                int offset = random.Next(length + 1);
                return Problem(offset, random.Next(Math.Min(180, length - offset) + 1), i.ToString());
            }).OrderBy(d => d.Span.Start).ToImmutableArray();
            var analysis = new LanguageAnalysis { Diagnostics = items };
            var index = new DiagnosticIndex(snapshot, items);
            for (int i = 0; i <= length; i++)
                Assert.Same(analysis.DiagnosticAt(i), index.At(i));
        }
    }

    [Fact]
    public void Large_index_skips_the_invisible_prefix_and_honors_cancellation()
    {
        const int count = 100_000;
        var snapshot = new EditorDocument(string.Concat(Enumerable.Repeat("x\n", count))).Snapshot;
        var items = Enumerable.Range(0, count).Select(i => Problem(i * 2, 1)).ToImmutableArray();
        var index = new DiagnosticIndex(snapshot, items);
        Assert.Equal(99_900, index.FirstCandidate(199_800));
        Assert.Equal((99_999, 1, 99_999), index.OnLine(99_999));
        Assert.Equal(items.Length, index.FirstCandidate(snapshot.Length));
        Assert.Throws<OperationCanceledException>(() => new DiagnosticIndex(snapshot, items, new CancellationToken(true)));
    }
}
