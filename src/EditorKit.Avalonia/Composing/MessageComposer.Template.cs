using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Media;

namespace EditorKit.Avalonia;

public sealed partial class MessageComposer
{
    private static Control BuildInput(MessageComposer box, INameScope names)
    {
        var input = new MessagePresenter
        {
            Name = "PART_TextPresenter",
            [!TextPresenter.TextProperty] = box[!TextProperty],
            [!TextPresenter.CaretIndexProperty] = box[!CaretIndexProperty],
            [!TextPresenter.SelectionStartProperty] = box[!SelectionStartProperty],
            [!TextPresenter.SelectionEndProperty] = box[!SelectionEndProperty],
            [!TextPresenter.CaretBrushProperty] = box[!CaretBrushProperty],
            [!TextPresenter.SelectionBrushProperty] = box[!SelectionBrushProperty],
            [!TextPresenter.SelectionForegroundBrushProperty] = box[!SelectionForegroundBrushProperty],
            [!TextPresenter.TextWrappingProperty] = box[!TextWrappingProperty],
            [!TextPresenter.TextAlignmentProperty] = box[!TextAlignmentProperty],
            [!TextPresenter.LineHeightProperty] = box[!LineHeightProperty],
            [!TextPresenter.LetterSpacingProperty] = box[!LetterSpacingProperty],
            [!TextPresenter.PasswordCharProperty] = box[!PasswordCharProperty],
            [!TextPresenter.RevealPasswordProperty] = box[!RevealPasswordProperty],
            [!TextPresenter.CaretBlinkIntervalProperty] = box[!CaretBlinkIntervalProperty]
        };
        names.Register(input.Name, input);
        var placeholder = new TextBlock
        {
            [!TextBlock.TextProperty] = box[!PlaceholderTextProperty],
            IsHitTestVisible = false, Opacity = 0.65, TextTrimming = TextTrimming.CharacterEllipsis
        };
        void Refresh() => placeholder.IsVisible = string.IsNullOrEmpty(input.Text) && string.IsNullOrEmpty(input.PreeditText);
        Refresh();
        input.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextPresenter.TextProperty || e.Property == TextPresenter.PreeditTextProperty) Refresh();
        };
        var scroll = new ScrollViewer
        {
            Name = "PART_ScrollViewer",
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new Panel { Children = { placeholder, input } }
        };
        names.Register(scroll.Name, scroll);
        return new Border
        {
            [!Border.PaddingProperty] = box[!PaddingProperty],
            [!Border.BackgroundProperty] = box[!BackgroundProperty],
            [!Border.BorderBrushProperty] = box[!BorderBrushProperty],
            [!Border.BorderThicknessProperty] = box[!BorderThicknessProperty],
            [!Border.CornerRadiusProperty] = box[!CornerRadiusProperty],
            ClipToBounds = true, Child = scroll
        };
    }
}
