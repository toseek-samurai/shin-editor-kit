using System.Text;
using EditorKit.Core;

namespace EditorKit.Tests;

public class BufferTests
{
    [Fact]
    public void Batched_edits_crossing_subtree_boundaries_match_the_string_model()
    {
        var random = new Random(122);
        var expected = string.Concat(Enumerable.Repeat("abcd0123", 1200));
        var doc = new EditorDocument(expected);
        for (int pass = 0; pass < 100; pass++)
        {
            var basis = doc.Snapshot;
            var edits = new List<TextEdit>();
            var output = new StringBuilder();
            int copied = 0;
            for (int start = 0; start < expected.Length;)
            {
                int length = Math.Min(random.Next(125), expected.Length - start);
                string value = random.Next(6) == 0
                    ? expected.Substring(start, length)
                    : new string((char)('A' + pass % 26), random.Next(135));
                edits.Add(new(new(0, start), new(0, start + length), value));
                output.Append(expected, copied, start - copied).Append(value);
                copied = start + length;
                start += length + random.Next(1, 96);
            }
            expected = output.Append(expected.AsSpan(copied)).ToString();
            edits.Reverse();
            doc.ApplyEdits(basis, edits.ToArray());
            Assert.Equal(expected, doc.GetText());
            Assert.Equal(expected.Length, doc.LongestLine);
        }
    }

    [Fact]
    public void A_batch_can_remove_an_entire_leaf_and_rejoin_CRLF()
    {
        var doc = new EditorDocument(new string('x', 2048));
        doc.ApplyEdits(doc.Snapshot,
            new TextEdit(default, new(0, 512), "a\r"),
            new TextEdit(new(0, 512), new(0, 732), ""),
            new TextEdit(new(0, 732), new(0, 1024), ""),
            new TextEdit(new(0, 1024), doc.End, "\nb"));
        Assert.Equal("a\r\nb", doc.GetText());
        Assert.Equal(2, doc.LineCount);
        Assert.Equal(1, doc.LongestLine);
        doc.Undo();
        Assert.Equal(2048, doc.Length);
        doc.Redo();
        Assert.Equal("b", doc.GetLine(1));
    }

    [Theory]
    [InlineData(512)]
    [InlineData(7031)]
    public void Multi_leaf_edits_match_an_independent_line_index(int seed)
    {
        var random = new Random(seed);
        string text = new string('a', 511) + "\r\n" + new string('z', 511);
        var doc = new EditorDocument(text);
        var states = new List<string> { text };
        string[] samples =
        [
            "a", "", "\r", "\n", "\r\n", "ab\r\ncd\nef\r", new string('b', 137),
            new string('d', 1031), string.Concat(Enumerable.Repeat("abcdef\r\n", 230))
        ];
        for (int i = 0; i < 350; i++)
        {
            var lines = Index(text);
            var first = random.Next(lines.Count);
            var last = random.Next(first, Math.Min(lines.Count, first + 8));
            int column = random.Next(lines[first].Length + 1);
            int stop = random.Next(first == last ? column : 0, lines[last].Length + 1);
            var insert = samples[random.Next(samples.Length)];
            var from = lines[first].Offset + column;
            var to = lines[last].Offset + stop;
            var previous = doc.Snapshot;
            doc.Replace(new(first, column), new(last, stop), insert);
            text = text[..from] + insert + text[to..];
            if (text != states[^1]) states.Add(text);
            else Assert.Same(previous, doc.Snapshot);

            Assert.Equal(text, doc.GetText());
            var expected = Index(text);
            Assert.Equal(expected.Count, doc.LineCount);
            Assert.Equal(expected.Max(x => x.Length), doc.LongestLine);
            foreach (int line in new[] { 0, expected.Count - 1, random.Next(expected.Count), Math.Min(first, expected.Count - 1) })
            {
                var (offset, length) = expected[line];
                Assert.Equal(text.Substring(offset, length), doc.GetLine(line));
                Assert.Equal(offset, doc.Snapshot.GetOffset(new(line, 0)));
                Assert.Equal(new TextPoint(line, length), doc.Snapshot.GetPoint(offset + length));
            }
        }

        for (int i = states.Count - 2; i >= 0; i--)
        {
            doc.Undo();
            Assert.Equal(states[i], doc.GetText());
        }
        Assert.False(doc.CanUndo);
        for (int i = 1; i < states.Count; i++)
        {
            doc.Redo();
            Assert.Equal(states[i], doc.GetText());
        }
    }

    [Fact]
    public void Repeated_prepend_and_append_preserve_the_middle()
    {
        var doc = new EditorDocument("center");
        var origin = doc.Snapshot;
        var row = new string('a', 1024) + "\n";
        for (var i = 0; i < 1200; i++)
        {
            doc.Replace(default, default, row);
            doc.Replace(doc.End, doc.End, row);
        }
        Assert.Equal(2401, doc.LineCount);
        Assert.Equal(1030, doc.LongestLine);
        Assert.Equal("center", doc.GetLineSlice(1200, 0, 6));
        Assert.Equal("center", origin.GetText());
        doc.Replace(new(0, 2), new(2000, 0), "z");
        Assert.Equal(401, doc.LineCount);
        Assert.Equal("aaz", doc.GetLineSlice(0, 0, 3));
        doc.Undo();
        Assert.Equal(2401, doc.LineCount);
    }

    private static List<(int Offset, int Length)> Index(string text)
    {
        var result = new List<(int, int)>();
        int offset = 0;
        foreach (var line in text.AsSpan().EnumerateLines())
        {
            result.Add((offset, line.Length));
            offset += line.Length;
            if (offset < text.Length) offset += text.AsSpan(offset).StartsWith("\r\n") ? 2 : 1;
        }
        return result;
    }
}
