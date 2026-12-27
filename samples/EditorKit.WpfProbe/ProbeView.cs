using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using EditorKit.Core;

namespace EditorKit.WpfProbe;

// Deliberately small second host. Only the document and editing commands are shared.
internal sealed class ProbeView : FrameworkElement, IDisposable
{
    private const double MarginX = 18;
    private readonly TextFormatter formatter = TextFormatter.Create();
    private readonly Paragraph paragraph;
    private readonly double height;
    private int first;

    public EditorSession Session { get; }
    public bool Painted { get; private set; }

    public ProbeView(EditorDocument document, double fontSize)
    {
        Session = new(document);
        paragraph = new(new RunStyle(fontSize));
        height = Math.Ceiling(fontSize * 1.6);
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.IBeam;
        document.Changed += OnChanged;
        IsKeyboardFocusedChanged += (_, _) => InvalidateVisual();
    }

    private void OnChanged(TextChange _) => InvalidateVisual();

    private TextLine Format(int index)
    {
        var source = new Source(Session.Document.GetLine(index), paragraph.DefaultTextRunProperties);
        return formatter.FormatLine(source, 0, Math.Max(1, ActualWidth - 2 * MarginX), paragraph, null);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.White, new Pen(Brushes.LightGray, 1), new Rect(RenderSize));
        double y = 12;
        for (int i = first; i < Session.Document.LineCount && y < ActualHeight; i++, y += height)
        {
            using var line = Format(i);
            if (i >= Session.Start.Line && i <= Session.End.Line)
            {
                int start = i == Session.Start.Line ? Session.Start.Column : 0;
                int end = i == Session.End.Line ? Session.End.Column : Session.Document.GetLineLength(i);
                if (end > start)
                    foreach (var bounds in line.GetTextBounds(start, end - start))
                        dc.DrawRectangle(Brushes.LightBlue, null,
                            new Rect(MarginX + bounds.Rectangle.X, y, bounds.Rectangle.Width, height));
            }
            line.Draw(dc, new(MarginX, y), InvertAxes.None);
            if (IsKeyboardFocused && i == Session.Caret.Line)
            {
                var x = MarginX + line.GetDistanceFromCharacterHit(new CharacterHit(Session.Caret.Column, 0));
                dc.DrawRectangle(Brushes.Teal, null, new Rect(x, y, 2, height));
            }
        }
        Painted = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var p = e.GetPosition(this);
        var index = Math.Clamp(first + (int)((p.Y - 12) / height), 0, Session.Document.LineCount - 1);
        using var line = Format(index);
        var hit = line.GetCharacterHitFromDistance(p.X - MarginX);
        var target = new TextPoint(index, hit.FirstCharacterIndex + hit.TrailingLength);
        if (e.ClickCount == 2) Session.SelectWord(target);
        else Session.MoveTo(target, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        InvalidateVisual();
    }

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
        Session.Insert(e.Text);
        e.Handled = true;
        Reveal();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        bool shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        bool ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        switch (e.Key)
        {
            case Key.Z when ctrl: Session.Undo(); break;
            case Key.Y when ctrl: Session.Redo(); break;
            case Key.A when ctrl: Session.Select(default, Session.Document.End); break;
            case Key.Left or Key.Right: Session.MoveHorizontal(e.Key == Key.Right, shift); break;
            case Key.Up or Key.Down: Session.MoveVertical(e.Key == Key.Up ? -1 : 1, shift); break;
            case Key.Enter: Session.Insert(Session.Document.NewLine); break;
            case Key.Tab: Session.Indent(outdent: shift); break;
            case Key.Delete or Key.Back: Session.Delete(e.Key == Key.Back); break;
            default: return;
        }
        e.Handled = true;
        Reveal();
    }

    private void Reveal()
    {
        var rows = Math.Max(1, (int)((ActualHeight - 12) / height));
        first = Math.Clamp(first, Math.Max(0, Session.Caret.Line - rows + 1), Session.Caret.Line);
        InvalidateVisual();
    }

    public void Dispose()
    {
        Session.Document.Changed -= OnChanged;
        Session.Dispose();
        formatter.Dispose();
    }

    private sealed class Source(string text, TextRunProperties style) : TextSource
    {
        public override TextRun GetTextRun(int index) => index < text.Length
            ? new TextCharacters(text, index, text.Length - index, style)
            : new TextEndOfParagraph(1);

        public override TextSpan<CultureSpecificCharacterBufferRange> GetPrecedingText(int limit) =>
            new(limit, new(CultureInfo.CurrentCulture, new CharacterBufferRange(text, 0, limit)));

        public override int GetTextEffectCharacterIndexFromTextSourceCharacterIndex(int index) => index;
    }

    private sealed class Paragraph(RunStyle style) : TextParagraphProperties
    {
        public override FlowDirection FlowDirection => FlowDirection.LeftToRight;
        public override TextAlignment TextAlignment => TextAlignment.Left;
        public override double LineHeight => 0;
        public override bool FirstLineInParagraph => true;
        public override TextRunProperties DefaultTextRunProperties => style;
        public override TextWrapping TextWrapping => TextWrapping.NoWrap;
        public override TextMarkerProperties? TextMarkerProperties => null;
        public override double Indent => 0;
    }

    private sealed class RunStyle(double size) : TextRunProperties
    {
        public override Typeface Typeface { get; } = new("Consolas");
        public override double FontRenderingEmSize => size;
        public override double FontHintingEmSize => size;
        public override TextDecorationCollection? TextDecorations => null;
        public override Brush ForegroundBrush => Brushes.MidnightBlue;
        public override Brush BackgroundBrush => Brushes.Transparent;
        public override CultureInfo CultureInfo => CultureInfo.CurrentCulture;
        public override TextEffectCollection? TextEffects => null;
    }
}
