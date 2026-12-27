using System.Collections.Immutable;
using System.Text;
using EditorKit.Core;
using Markdig.Syntax;

namespace EditorKit.Markdown;

/// <summary>Top-level fenced languages selected by the host. Does not render HTML or load external content.</summary>
public static class MarkdownLanguage
{
    /// <summary>Register a case-insensitive first info word and its provider, for example ("JSON", json).</summary>
    public static EditorLanguage Create(params (string Name, EditorLanguage Language)[] fences)
    {
        var languages = fences.ToDictionary(pair => pair.Name, StringComparer.OrdinalIgnoreCase);
        return CompositeLanguage.Create(Parse, typed =>
        {
            foreach (var (_, language) in languages.Values)
                if (language.Completion?.IsTrigger(typed) == true) return true;
            return false;
        });

        LanguageLayout Parse(TextSnapshot snapshot, CancellationToken token)
        {
            if (snapshot.Length > 1 << 20 || snapshot.LineCount > 50_000)
                return new(new() { Diagnostics = [Limit("Markdown analysis limit reached.")] }, []);

            var outer = ImmutableArray.CreateBuilder<SyntaxToken>();
            var regions = ImmutableArray.CreateBuilder<LanguageRegion>();
            var folds = ImmutableArray.CreateBuilder<FoldRange>();
            var diagnostics = ImmutableArray.CreateBuilder<Diagnostic>();
            string source = snapshot.GetText();
            var document = Markdig.Markdown.Parse(source);
            foreach (var block in document)
            {
                token.ThrowIfCancellationRequested();
                if (block is HeadingBlock heading)
                {
                    Mark(heading.Line, TokenKind.Function, "Heading");
                    continue;
                }
                if (block is not FencedCodeBlock fence) continue;
                int first = fence.Line + 1;
                bool closed = fence.ClosingFencedCharCount > 0;
                int last = closed ? snapshot.GetPoint(fence.Span.End).Line : snapshot.LineCount;
                Mark(fence.Line, TokenKind.Keyword, fence.Info);
                if (closed)
                {
                    Mark(last, TokenKind.Keyword, fence.Info);
                    if (last > first) folds.Add(new(fence.Line, last));
                }
                if (last <= first || fence.Info is null || !languages.TryGetValue(fence.Info, out var binding)) continue;
                if (regions.Count == 64)
                {
                    diagnostics.Add(Limit("Only the first 64 registered code blocks are analyzed."));
                    break;
                }

                // Keep indentation and internal line endings verbatim. The newline
                // separating the last content line from the closer belongs to Markdown.
                int start = snapshot.GetOffset(new(first, 0));
                int end = snapshot.GetOffset(new(last - 1, snapshot.GetLineLength(last - 1)));
                var projection = new TextProjection(snapshot, new(start, end - start));
                string delimiter = new(fence.FencedChar, fence.OpeningFencedCharCount);
                bool hasMarker = source.AsSpan(start, end - start).Contains(fence.FencedChar);
                regions.Add(new(binding.Name, projection, binding.Language)
                {
                    Allows = edits => PreservesFence(snapshot, delimiter, hasMarker, edits)
                });
            }
            return new(new()
            {
                Tokens = outer.ToImmutable(),
                Folds = folds.ToImmutable(),
                Diagnostics = diagnostics.ToImmutable()
            }, regions.ToImmutable());

            void Mark(int line, TokenKind kind, string? hint)
            {
                int length = snapshot.GetLineLength(line);
                if (length > 0) outer.Add(new(new(snapshot.GetOffset(new(line, 0)), length), kind, hint));
            }
        }
    }

    private static Diagnostic Limit(string message) =>
        new(default, message, DiagnosticSeverity.Information) { Code = "markdown.limit" };

    // Check the combined edit, not just its inserted text: deleting a character
    // between two runs of backticks can turn the entire line into a closer.
    private static bool PreservesFence(TextSnapshot source, string delimiter, bool hasMarker, ImmutableArray<TextEdit> edits)
    {
        if (!hasMarker && edits.Length == 1 && !edits[0].Text.Contains(delimiter[0])) return true;
        if (edits.Length == 1)
        {
            var edit = edits[0];
            if (!edit.Text.Contains(delimiter[0]) && !source.GetLine(edit.Start.Line).Contains(delimiter[0]) &&
                (edit.Start.Line == edit.End.Line || !source.GetLine(edit.End.Line).Contains(delimiter[0]))) return true;
        }
        var lines = new StringBuilder();
        TextPoint at = default;
        bool first = true;
        foreach (var edit in edits.OrderBy(e => e.Start))
        {
            if (first) at = new(edit.Start.Line, 0);
            if (edit.Start.CompareTo(at) < 0) return false;
            lines.Append(source.GetText(at, edit.Start)).Append(edit.Text);
            at = edit.End;
            first = false;
        }
        lines.Append(source.GetText(at, new(at.Line, source.GetLineLength(at.Line))));
        foreach (var line in lines.ToString().AsSpan().EnumerateLines())
        {
            var body = line.Trim();
            if (body.StartsWith(delimiter, StringComparison.Ordinal) && body.TrimStart(delimiter[0]).IsEmpty)
                return false;
        }
        return true;
    }
}
