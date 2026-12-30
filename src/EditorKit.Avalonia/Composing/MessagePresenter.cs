using Avalonia;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;
using EditorKit.Core;

namespace EditorKit.Avalonia;

/// <summary>Uses the same styled layout for text drawing, hit testing, caret movement and selection.</summary>
internal sealed class MessagePresenter : TextPresenter
{
    private double width;
    internal void Refresh() => InvalidateTextLayout();

    /// <inheritdoc/>
    protected override Size MeasureOverride(Size availableSize)
    {
        width = availableSize.Width;
        return base.MeasureOverride(availableSize);
    }

    /// <inheritdoc/>
    protected override Size ArrangeOverride(Size finalSize)
    {
        width = finalSize.Width;
        return base.ArrangeOverride(finalSize);
    }

    /// <inheritdoc/>
    protected override TextLayout CreateTextLayout()
    {
        if (TemplatedParent is not MessageComposer owner || !string.IsNullOrEmpty(PreeditText) ||
            owner.Message.Text != Text || PasswordChar != default)
            return base.CreateTextLayout();

        var spans = new List<ValueSpan<TextRunProperties>>();
        int offset = 0;
        foreach (var (value, style) in owner.Message.Runs)
        {
            if (style != default)
            {
                var code = style.Marks.HasFlag(MessageMark.Code);
                var face = new Typeface(code ? owner.CodeFont : FontFamily,
                    style.Marks.HasFlag(MessageMark.Italic) || style.Marks.HasFlag(MessageMark.Quote) ? FontStyle.Italic : FontStyle,
                    style.Marks.HasFlag(MessageMark.Bold) ? FontWeight.Bold : FontWeight, FontStretch);
                var brush = style.Link != null || style.Marks.HasFlag(MessageMark.Quote) ? owner.AccentBrush : Foreground;
                spans.Add(new(offset, value.Length, new GenericTextRunProperties(face, FontSize,
                    style.Link != null ? TextDecorations.Underline : null,
                    brush, code ? owner.CodeBackground : null, fontFeatures: FontFeatures)));
            }
            offset += value.Length;
        }
        if (spans.Count == 0) return base.CreateTextLayout();
        return new TextLayout(Text, new Typeface(FontFamily, FontStyle, FontWeight, FontStretch),
            FontSize, Foreground, TextAlignment, TextWrapping, null, null, FlowDirection,
            width > 0 ? width : double.PositiveInfinity, double.PositiveInfinity, LineHeight,
            LetterSpacing, 0, FontFeatures, spans);
    }
}
