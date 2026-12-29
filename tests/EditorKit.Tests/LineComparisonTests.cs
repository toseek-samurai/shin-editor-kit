using EditorKit.Core;

namespace EditorKit.Tests;

public sealed class LineComparisonTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;
    private static TextSnapshot Snapshot(string text) => new EditorDocument(text).Snapshot;

    [Fact]
    public void PreservesInsertionsDeletionsAndDistantChanges()
    {
        var left = Snapshot("head\none\nanchor\nmiddle\nend");
        var right = Snapshot("new\nhead\nanchor\nmiddle\ntail");
        var blocks = LineComparison.Compare(left, right, Stop);
        Assert.Equal([new LineChange(0, 0, 0, 1), new(1, 1, 2, 0), new(4, 1, 4, 1)], blocks.ToArray());
        Assert.Empty(LineComparison.Compare(left, Snapshot(left.GetText()), Stop));
        Assert.NotEmpty(LineComparison.Compare(Snapshot("a\nb"), Snapshot("a\r\nb"), Stop));
        Assert.NotEmpty(LineComparison.Compare(Snapshot("a\n"), Snapshot("a"), Stop));
        Assert.Throws<OperationCanceledException>(() => LineComparison.Compare(left, left, new(true)));
    }

    [Fact]
    public void UnchangedGapsAlwaysMatchIncludingDuplicateLinesAndMoves()
    {
        var random = new Random(33);
        string Generate() => string.Concat(Enumerable.Range(0, random.Next(90)).Select(_ => random.Next(15) + "\n"));
        for (int run = 0; run < 300; run++)
        {
            var a = Snapshot(Generate());
            var b = Snapshot(Generate());
            var blocks = LineComparison.Compare(a, b, Stop);
            int left = 0, right = 0;
            foreach (var block in blocks)
            {
                Assert.True(block.BeforeCount + block.AfterCount > 0);
                Assert.Equal(block.BeforeStart - left, block.AfterStart - right);
                Assert.True(block.BeforeStart >= left);
                while (left < block.BeforeStart) Assert.Equal(a.GetLine(left++), b.GetLine(right++));
                left += block.BeforeCount;
                right += block.AfterCount;
            }
            Assert.Equal(a.LineCount - left, b.LineCount - right);
            while (left < a.LineCount) Assert.Equal(a.GetLine(left++), b.GetLine(right++));
        }
    }

    [Fact]
    public void DenseInputAvoidsUnboundedIndexAndChecksTail()
    {
        var text = new string('\n', 100_000) + "end";
        var snapshot = Snapshot(text);
        Assert.Empty(LineComparison.Compare(snapshot, Snapshot(text), Stop));
        var block = Assert.Single(LineComparison.Compare(snapshot, Snapshot(text[..^1] + "X"), Stop));
        Assert.Equal(new LineChange(0, 100_001, 0, 100_001), block);
    }
}
