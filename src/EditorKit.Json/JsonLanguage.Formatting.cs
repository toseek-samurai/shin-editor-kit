using System.Text;
using System.Text.Json;
using EditorKit.Core;

namespace EditorKit.Json;

public sealed partial class JsonLanguage
{
    /// <inheritdoc/>
    public ValueTask<string?> FormatAsync(FormatRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Range.Length > JsonTokens.MaxLength) return default;
        var text = request.GetText();
        var tokens = JsonTokens.Scan(text, null, cancellationToken);
        if (tokens is null) return default;
        try
        {
            using var parsed = JsonDocument.Parse(text);
        }
        catch (JsonException) { return default; }

        // Reformat whitespace only. Preserve duplicate keys, escaped spellings and exact numbers.
        var start = request.Snapshot.GetPoint(request.Range.Start);
        var prefix = request.Snapshot.GetLineSlice(start.Line, 0, Math.Min(start.Column, 256));
        prefix = prefix[..(prefix.Length - prefix.AsSpan().TrimStart(" \t").Length)];
        var output = new StringBuilder(text.Length);
        int depth = 0;
        char previous = '\0';
        foreach (var token in tokens.Items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool closing = token.Kind is ']' or '}';
            if (closing) depth--;
            bool opening = previous is '[' or '{';
            if (previous == ',' || opening != closing)
                output.Append(request.NewLine).Append(prefix).Append(' ', depth * request.TabSize);
            else if (previous == ':') output.Append(' ');
            output.Append(text, token.Start, token.End - token.Start);
            if (token.Kind is '[' or '{') depth++;
            if (output.Length > JsonTokens.MaxLength) return default;
            previous = token.Kind;
        }
        if (text.EndsWith('\n') || text.EndsWith('\r')) output.Append(request.NewLine);
        return new(output.ToString());
    }
}
