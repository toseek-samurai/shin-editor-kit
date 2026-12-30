using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using EditorKit.Avalonia;
using EditorKit.Core;
using EditorKit.Markdown;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    private async Task CheckComposerAsync(string path)
    {
        var host = (Grid)Content!;
        var box = new MessageComposer
        {
            Width = 430, FontSize = 16, LineHeight = 23, Height = 112, Padding = new Thickness(16),
            Foreground = Brushes.White, Background = Brush.Parse("#11202D"), AccentBrush = Brush.Parse("#70D9C5")
        };
        Grid.SetRow(box, 2);
        host.Children.Add(box);
        try
        {
            box.Focus();
            int writes = 0;
            box.MessageChanged += (_, _) => writes++;
            box.LoadMessage(MessageMarkdown.Parse("Ready for review"));
            box.SelectRange(10, 6);
            box.Toggle(MessageMark.Bold);
            Check(writes == 1 && MessageMarkdown.Write(box.Message) == "Ready for **review**", "Styled selection");
            Check(box.UndoMessage() && box.SelectedText == "review" && box.RedoMessage(), "Formatting history");
            box.SelectRange(0, 5);
            box.Toggle(MessageMark.Italic);
            box.SelectRange(box.Message.Text.Length, 0);
            box.Toggle(MessageMark.Bold);
            SendInput(box, new TextInputEventArgs { RoutedEvent = TextInputEvent, Text = " today" });
            Check(box.Message.Text == "Ready for review today" && box.Message.StyleAt(17, 5).Marks == MessageMark.None,
                "Pending insertion style and native input");
            box.SelectRange(0, 5);
            ViewA.Focus();
            Check(box.SelectedText == "Ready", "Toolbar focus preserves the link label");
            box.Focus();
            Check(box.SetLink("https://example.org/") && !box.SetLink("file:///tmp"), "Link target");
            box.LoadMessage(box.Message);
            Check(!box.UndoMessage(), "Even an identical replacement starts new history");
            box.LoadMessage(MessageMarkdown.Parse("> one\n> two"));
            box.SelectRange(0, box.Message.Text.Length);
            box.Toggle(MessageMark.Quote);
            Check(MessageMarkdown.Write(box.Message) == "one\ntwo", "Unquoting both lines");
            SendInput(box, new TextInputEventArgs { RoutedEvent = TextInputEvent, Text = "A\U0001F680B" });
            box.SelectRange(1, 2);
            box.Toggle(MessageMark.Bold);
            Check(box.UndoMessage() && box.SelectedText == "\U0001F680" && box.UndoMessage() &&
                box.Message.Text == "one\ntwo", "Native selection and Unicode undo");
            box.SelectRange(0, 0);
            box.LoadMessage(MessageMarkdown.Parse("**Ready for review**  /  _Today_\n> Check the release notes before sending.\n`v2.0`   [Open changes](https://example.org/)"));
            Check(!box.UndoMessage() && !box.RedoMessage(), "Loading clears message history");
            await Task.Delay(100);
            var presenter = box.GetVisualDescendants().OfType<global::Avalonia.Controls.Presenters.TextPresenter>().Single();
            Check(presenter.TextLayout.TextLines.Count >= 3, "Multiline message layout");
            using var image = new RenderTargetBitmap(PixelSize.FromSize(box.Bounds.Size, 1));
            image.Render(box);
            image.Save(Path.Combine(path, "composer.png"), PngBitmapEncoderOptions.Default);
        }
        finally { host.Children.Remove(box); }
    }
}
