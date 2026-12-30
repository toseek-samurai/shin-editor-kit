using EditorKit.Core;
using EditorKit.Markdown;

namespace EditorKit.Tests;

public sealed class MessageTests
{
    [Fact]
    public void EditsUseVisibleRangesAndPreserveSurroundingFormatting()
    {
        var first = MessageMarkdown.Parse("**a note** for *you*");
        var next = first.Replace(2, 4, new MessageText("report", new(MessageMark.Code)));
        Assert.Equal("a report for you", next.Text);
        Assert.Equal(MessageMark.Bold, next.StyleAt(0, 2).Marks);
        Assert.Equal(MessageMark.Code, next.StyleAt(2, 6).Marks);
        Assert.Equal(MessageMark.None, next.StyleAt(1, 2).Marks);
        Assert.Equal(MessageMark.Italic, next.StyleAt(next.Text.Length).Marks);
        Assert.Equal("a note for you", first.Text);
        Assert.Equal(next.Runs.ToArray(), MessageMarkdown.Parse(MessageMarkdown.Write(next)).Runs.ToArray());
    }

    [Theory]
    [InlineData("**Release** for _test_ at `main`", "Release for test at main")]
    [InlineData("**bold _both_**", "bold both")]
    [InlineData("> one\r\n> two", "one\ntwo")]
    [InlineData("[reference](https://example.org/wiki/a_(b))", "reference")]
    [InlineData("```sql\nselect * from t;\n```", "select * from t;")]
    [InlineData("[blocked](javascript:noop)", "[blocked](javascript:noop)")]
    [InlineData("account_user_id @first_last_name", "account_user_id @first_last_name")]
    [InlineData("a * b + 2", "a * b + 2")]
    public void StorageKeepsSupportedStylesAndLiteralText(string markdown, string visible)
    {
        var message = MessageMarkdown.Parse(markdown);
        Assert.Equal(visible, message.Text);
        var restored = MessageMarkdown.Parse(MessageMarkdown.Write(message));
        Assert.Equal(message.Text, restored.Text);
        Assert.Equal(message.Runs.ToArray(), restored.Runs.ToArray());
    }

    [Theory]
    [InlineData("file:///tmp/a")]
    [InlineData("https://")]
    [InlineData("https://example.org/\nb")]
    [InlineData("https://user@example.org/")]
    [InlineData("https://example.org/bad)")]
    [InlineData("data:text/plain,hello")]
    public void UnsafeTargetsAreNeverRuns(string url)
    {
        Assert.False(MessageStyle.IsWebLink(url));
        Assert.Throws<ArgumentException>(() => new MessageText("label", new(Link: url)));
    }

    [Fact]
    public void FormattingNeverSplitsASurrogateAndCoalescesNeighbours()
    {
        var text = new MessageText("A\U0001F680B");
        Assert.Throws<ArgumentException>(() => text.Replace(2, 1, MessageText.Empty));
        var result = text.Format(1, 2, s => s with { Marks = MessageMark.Bold });
        Assert.Equal(3, result.Runs.Length);
        Assert.Equal(text.Text, result.Text);
        Assert.Single(result.Format(1, 2, _ => default).Runs);
    }

    [Fact]
    public void ItalicSelectionInsideWordKeepsItsOffsets()
    {
        var value = new MessageText("abc").Format(1, 1, _ => new MessageStyle(MessageMark.Italic));
        Assert.Equal(value.Runs.ToArray(), MessageMarkdown.Parse(MessageMarkdown.Write(value)).Runs.ToArray());
    }

    [Fact]
    public void MixedInlineFormattingIsReversible()
    {
        var styles = Enumerable.Range(0, 8).Select(i => new MessageStyle((MessageMark)i)).ToArray();
        foreach (var a in styles)
        foreach (var b in styles)
        {
            var doc = new MessageText([new("a", a), new("b", b)]);
            var wire = MessageMarkdown.Write(doc);
            Assert.Equal(doc.Runs.ToArray(), MessageMarkdown.Parse(wire).Runs.ToArray());
        }
    }

    [Fact]
    public void TypedDelimitersAreLiteralAndLinksDoNotLeakIntoFurtherTyping()
    {
        var text = new MessageText(@"*quiet* [ok] a_b_c \path > hello", new(Link: "https://example.org/"));
        var wire = MessageMarkdown.Write(text);
        var parsed = MessageMarkdown.Parse(wire);
        Assert.Equal(text.Text, parsed.Text);
        Assert.Equal("https://example.org/", parsed.StyleAt(0, 3).Link);
        Assert.Null(parsed.StyleAt(text.Text.Length).Link);
    }
}
