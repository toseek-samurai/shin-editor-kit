using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Automation.Text;
using System.Windows.Interop;
using EditorKit.Core;
using EditorKit.Wpf;

namespace EditorKit.WpfProbe;

internal static partial class Smoke
{
    private static async Task CheckAutomationAsync(Window window, CodeEditor view)
    {
        const string original = "A\u0301 \U0001F680\r\nalpha beta\r\ngamma";
        var document = new EditorDocument(original);
        view.Document = document;
        await Frame(window);
        var peer = UIElementAutomationPeer.CreatePeerForElement(view)!;
        var text = (ITextProvider)peer.GetPattern(PatternInterface.Text)!;
        var whole = text.DocumentRange;
        Check(whole.GetText(-1) == original && whole.GetText(1) == "" && whole.GetText(4) == "A\u0301 ",
            "Bounded text preserves graphemes");
        Check(text.SupportedTextSelection == SupportedTextSelection.Multiple, "Multiple selection contract");
        var range = text.GetSelection().Single();
        Check(range.GetText(-1) == "", "Initial degenerate caret");
        range.ExpandToEnclosingUnit(TextUnit.Character);
        Check(range.GetText(-1) == "A\u0301", "Expand a grapheme");
        Check(range.Move(TextUnit.Character, 2) == 2 && range.GetText(-1) == "\U0001F680", "Move over surrogate pair");
        Check(range.Move(TextUnit.Character, 1) == 1 && range.GetText(-1) == "\r\n", "CRLF is one unit");
        Check(range.MoveEndpointByUnit(TextPatternRangeEndpoint.End, TextUnit.Character, 1) == 1 &&
            range.GetText(-1) == "\r\na", "Endpoint motion");
        var alpha = whole.FindText("ALPHA", false, true)!;
        var beta = whole.FindText("beta", true, false)!;
        Check(alpha.GetText(-1) == "alpha" && alpha.Compare(alpha.Clone()), "Ordinal search and clone");
        Check(alpha.CompareEndpoints(TextPatternRangeEndpoint.End, beta, TextPatternRangeEndpoint.Start) < 0,
            "Ordered endpoints");
        alpha.Select();
        beta.AddToSelection();
        Check(text.GetSelection().Select(r => r.GetText(-1)).SequenceEqual(["alpha", "beta"]), "Disjoint selection");
        alpha.RemoveFromSelection();
        Check(view.SelectedText == "beta" && text.GetSelection().Length == 1, "Remove one range");
        var line = beta.Clone();
        line.ExpandToEnclosingUnit(TextUnit.Line);
        Check(line.GetText(-1) == "alpha beta\r\n", "Line delimiters");
        line.Select();
        beta.RemoveFromSelection();
        Check(text.GetSelection().Select(r => r.GetText(-1)).SequenceEqual(["alpha ", "\r\n"]), "Split selection");
        beta.Select();
        var bounds = beta.GetBoundingRectangles();
        Check(bounds is [_, _, > 0, > 0], "Screen rectangle for text");
        var hit = text.RangeFromPoint(new Point(bounds[0] + bounds[2] / 2, bounds[1] + bounds[3] / 2));
        hit.ExpandToEnclosingUnit(TextUnit.Word);
        Check(hit.Compare(beta) && text.GetVisibleRanges().Any(r => r.GetText(-1).Contains("beta")),
            "Screen hit test and visibility");
        Check(whole.GetAttributeValue(TextPatternIdentifiers.IsReadOnlyAttribute.Id) is false &&
            whole.FindAttribute(TextPatternIdentifiers.IsReadOnlyAttribute.Id, true, false) is null, "Editable attribute");
        document.Replace(default, default, "header\r\n");
        Check(beta.GetText(-1) == "beta" && whole.GetText(-1) == document.GetText(), "Track edit before retained range");
        view.Undo();
        Check(beta.GetText(-1) == "beta", "Track undo");
        beta.Select();
        var handle = new WindowInteropHelper(window).Handle;
        await Task.Run(() => VerifyNativeClient(handle, original)).WaitAsync(TimeSpan.FromSeconds(10));

        view.Document = EditorDocument.ReadOnly(document.Snapshot);
        try
        {
            whole.GetText(-1);
            throw new InvalidOperationException("Range survived a document switch");
        }
        catch (ElementNotAvailableException) { }
        Check(text.DocumentRange.GetAttributeValue(TextPatternIdentifiers.IsReadOnlyAttribute.Id) is true,
            "Read-only snapshot still supports navigation");
        view.Document = new(new string('x', 16_382) + "needle" + new string('\n', 200) + "target");
        var large = text.DocumentRange;
        Check(large.FindText("needle", false, false)!.GetText(-1) == "needle", "Search across windows");
        var target = large.FindText("target", true, false)!;
        Check(target.GetBoundingRectangles().Length == 0, "Offscreen range has no rectangle");
        var before = view.Caret;
        target.ScrollIntoView(false);
        await Frame(window);
        Check(view.Caret == before && target.GetBoundingRectangles().Length == 4, "Reveal without selecting");
        Console.WriteLine("WPF Text pattern: client, Unicode movement, search, multi-selection, tracking and bounds passed.");
    }

    // Use the OS broker on an MTA thread and inspect only this window's own source editor.
    private static void VerifyNativeClient(IntPtr window, string expected)
    {
        var root = AutomationElement.FromHandle(window);
        var source = root.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "SettingsSource"));
        Check(source is not null, "WPF client discovers the source editor");
        var provider = (TextPattern)source!.GetCurrentPattern(TextPattern.Pattern);
        Check(provider.DocumentRange.GetText(-1) == expected, "UI Automation reads the active text");
        Check(provider.GetSelection().Single().GetText(-1) == "beta", "UI Automation reads selection");
    }
}
