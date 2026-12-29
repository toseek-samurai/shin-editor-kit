namespace EditorKit.Core;

/// <summary>Produce replacement text for exactly the requested range. Return null for unsupported input.</summary>
public interface IEditorFormatter
{
    /// <summary>Runs on a worker; never mutate the document or the host.</summary>
    ValueTask<string?> FormatAsync(FormatRequest request, CancellationToken cancellationToken);
}

/// <summary>A bounded formatting request in one immutable revision. Indentation uses spaces.</summary>
public sealed class FormatRequest
{
    /// <summary>Source revision.</summary>
    public TextSnapshot Snapshot { get; }
    /// <summary>The exact selection, or the entire document.</summary>
    public TextSpan Range { get; }
    /// <summary>Preferred indentation width, 1 through 32.</summary>
    public int TabSize { get; }
    /// <summary>The document's original line ending.</summary>
    public string NewLine { get; }

    /// <summary>Create a request for an editable range. No text is copied here.</summary>
    public FormatRequest(TextSnapshot snapshot, TextSpan range, int tabSize, string newLine)
    {
        if (!range.IsEditableIn(snapshot)) throw new ArgumentOutOfRangeException(nameof(range));
        if (tabSize is < 1 or > 32) throw new ArgumentOutOfRangeException(nameof(tabSize));
        if (newLine is not ("\n" or "\r" or "\r\n")) throw new ArgumentException("Invalid newline.", nameof(newLine));
        (Snapshot, Range, TabSize, NewLine) = (snapshot, range, tabSize, newLine);
    }

    /// <summary>Read only the requested fragment.</summary>
    public string GetText() => Snapshot.GetText(Snapshot.GetPoint(Range.Start), Snapshot.GetPoint(Range.End));

    /// <summary>Apply a nonempty replacement once, rejecting stale, read-only or over-budget changes.</summary>
    public bool TryApply(EditorDocument document, string? replacement) =>
        !string.IsNullOrEmpty(replacement) && document.TryApplySuggestion(Snapshot,
            [new(Snapshot.GetPoint(Range.Start), Snapshot.GetPoint(Range.End), replacement)]);
}
