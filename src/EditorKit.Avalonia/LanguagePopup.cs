using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using EditorKit.Core;

namespace EditorKit.Avalonia;

// A child of the text surface, not a native window. The keyboard and IME stay
// with the editor, even when a suggestion is chosen with the mouse.
internal sealed class LanguagePopup : Border
{
    private static readonly Cursor Hand = new(StandardCursorType.Hand);
    private ImmutableArray<CompletionItem> items = [];
    private int selected;

    public LanguagePopup()
    {
        IsVisible = false;
        ClipToBounds = true;
        Cursor = Cursor.Default;
        CornerRadius = new(6);
        BorderThickness = new(1);
        Padding = new(4);
        MaxWidth = 328;
        ZIndex = 1;
    }

    public event Action<CompletionItem>? Accepted;
    public event Action? FixAccepted;
    public QuickFix? Fix { get; private set; }
    public SignatureHelp? Signature { get; private set; }
    public CompletionItem? Selected => items.IsEmpty ? null : items[selected];
    public Rect Anchor { get; private set; }

    public void Close()
    {
        IsVisible = false;
        Child = null;
        Fix = null;
        Signature = null;
        items = [];
        selected = 0;
    }

    public void ShowInfo(Rect anchor, string text)
    {
        Close();
        Anchor = anchor;
        var colors = Open(interactive: false);
        Child = Label(text, colors.Ink, lines: 5);
    }

    public void ShowSignature(Rect anchor, SignatureHelp help)
    {
        Close();
        Anchor = anchor;
        Signature = help;
        var colors = Open(interactive: false);
        var caption = Label(help.Label, colors.Ink, lines: 5);
        if (help.ActiveParameter is { Length: > 0 } part && part.Fits(help.Label.Length))
        {
            caption.Text = null;
            caption.Inlines =
            [
                new Run(help.Label[..part.Start]),
                new Run(help.Label[part.Start..part.End]) { Foreground = colors.Accent, FontWeight = FontWeight.Bold },
                new Run(help.Label[part.End..])
            ];
        }
        AutomationProperties.SetName(caption, help.Label);
        Child = caption;
    }

    public void ShowFix(Rect anchor, string message, QuickFix fix)
    {
        Close();
        Anchor = anchor;
        Fix = fix;
        var colors = Open(interactive: true);
        var button = new Button
        {
            Content = Label(fix.Title, colors.Accent, lines: 2),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Background = colors.Selection, Cursor = Hand, Padding = new(0),
            BorderThickness = new(0), CornerRadius = new(3), Height = double.NaN, Focusable = false
        };
        AutomationProperties.SetName(button, fix.Title);
        button.Click += (_, _) => FixAccepted?.Invoke();
        Child = new StackPanel { Spacing = 3, Children = { Label(message, colors.Ink, lines: 3), button } };
    }

    public void Suggest(Rect anchor, ImmutableArray<CompletionItem> suggestions)
    {
        Anchor = anchor;
        items = suggestions;
        selected = 0;
        ShowItems();
    }

    public void Move(int delta)
    {
        selected = (selected + items.Length + delta) % items.Length;
        ShowItems();
    }

    private void ShowItems()
    {
        var colors = Open(interactive: true);
        var list = new StackPanel();
        int first = Math.Clamp(selected - 2, 0, Math.Max(0, items.Length - 6));
        for (int i = first; i < Math.Min(first + 6, items.Length); i++)
        {
            var item = items[i];
            var label = Label(item.Label, colors.Ink);
            var detail = Label(item.Detail ?? "", colors.Accent);
            detail.FontSize = 12;
            detail.MaxWidth = 100;
            Grid.SetColumn(detail, 1);
            var button = new Button
            {
                Content = new Grid { ColumnDefinitions = new("*,Auto"), Children = { label, detail } },
                Height = 29, MinHeight = 0, Padding = new(0), BorderThickness = new(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new(3), Focusable = false, Cursor = Hand,
                Background = i == selected ? colors.Selection : Brushes.Transparent
            };
            AutomationProperties.SetName(button, item.Label);
            button.Click += (_, _) => Accepted?.Invoke(item);
            list.Children.Add(button);
        }

        var current = items[selected];
        var description = Label(current.Description ?? current.InsertText, colors.Muted, lines: 2);
        description.FontSize = 12;
        var count = Label($"{selected + 1} / {items.Length}", colors.Muted);
        count.FontSize = 11;
        Grid.SetColumn(count, 1);
        list.Children.Add(new Border
        {
            BorderThickness = new(0, 1, 0, 0), BorderBrush = colors.Edge, Margin = new(4, 4, 4, 0),
            Child = new Grid { ColumnDefinitions = new("*,Auto"), Children = { description, count } }
        });
        Child = list;
    }

    private PopupColors Open(bool interactive)
    {
        IsHitTestVisible = interactive;
        IsVisible = true;
        var colors = ActualThemeVariant == ThemeVariant.Light ? PopupColors.Light : PopupColors.Dark;
        BorderBrush = colors.Edge;
        Background = colors.Surface;
        return colors;
    }

    private static TextBlock Label(string text, IBrush foreground, int lines = 1) => new()
    {
        Text = text, FontSize = 13, Foreground = foreground,
        VerticalAlignment = VerticalAlignment.Center, Margin = new(8, 5),
        TextWrapping = lines == 1 ? TextWrapping.NoWrap : TextWrapping.Wrap,
        MaxLines = lines, TextTrimming = TextTrimming.CharacterEllipsis
    };

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (items.IsEmpty || e.Delta.Y == 0) return;
        Move(e.Delta.Y > 0 ? -1 : 1);
        e.Handled = true;
    }

    private sealed record PopupColors(IBrush Surface, IBrush Edge, IBrush Ink, IBrush Muted, IBrush Accent, IBrush Selection)
    {
        public static readonly PopupColors Dark = new(Brush.Parse("#202630"), Brush.Parse("#495467"),
            Brush.Parse("#F2F5FA"), Brush.Parse("#B8C0D0"), Brush.Parse("#70E6C6"), Brush.Parse("#304B64"));
        public static readonly PopupColors Light = new(Brushes.White, Brush.Parse("#BECADB"),
            Brush.Parse("#192636"), Brush.Parse("#465675"), Brush.Parse("#006E59"), Brush.Parse("#D7EDF6"));
    }
}
