using EditorKit.Core;
using TreeSitter;

namespace EditorKit.TreeSitter;

internal static class SyntaxRecovery
{
    // Try one bounded, local punctuation proposal. A clean parse is required;
    // the original tree, source coordinates and undo history remain untouched.
    public static SyntaxReport Verify(Parser parser, string grammar, string source, SyntaxReport report, CancellationToken token)
    {
        if (source.Length > 32_768 || report.Analysis.Diagnostics.Length != 1) return report;
        var issue = report.Analysis.Diagnostics[0];
        var at = report.Text.GetPoint(issue.Span.Start);
        string symbol;
        if (grammar == "python" && issue.Code == "syntax.unexpected")
        {
            var line = report.Text.GetLine(at.Line).AsSpan().TrimEnd();
            var header = line.TrimStart();
            if (!(header.StartsWith("def ") || header.StartsWith("async def ") || header.StartsWith("class ")) ||
                !header.EndsWith(")")) return report;
            at = new(at.Line, line.Length);
            symbol = ":";
        }
        else if (report.MissingToken is ";" or ":" or ")" or "]" or "}")
            symbol = report.MissingToken;
        else return report;

        token.ThrowIfCancellationRequested();
        int index = report.Text.GetOffset(at);
        using var trial = parser.Parse(source.Insert(index, symbol));
        if (trial == null || trial.RootNode.HasError) return report;
        var precise = new Diagnostic(new(index, 0), $"Expected '{symbol}'.")
        {
            Code = "syntax.missing",
            Fix = new QuickFix($"Insert '{symbol}'", report.Text, new TextEdit(at, at, symbol))
        };
        return report with { Analysis = report.Analysis with { Diagnostics = [precise] } };
    }
}
