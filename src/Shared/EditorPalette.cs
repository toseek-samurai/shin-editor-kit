using System.Collections.Immutable;
using EditorKit.Core;
#if WINDOWS
using System.Windows.Media;
using Paint = System.Windows.Media.Brush;
namespace EditorKit.Wpf;
#else
using Avalonia.Media;
using Paint = Avalonia.Media.IBrush;
namespace EditorKit.Avalonia;
#endif

/// <summary>Per-view native brushes. Start with Dark or Light and use a with-expression to override roles.</summary>
public sealed record EditorPalette
{
    /// <summary>Dark editor colors.</summary>
    public static EditorPalette Dark { get; } = new(true);
    /// <summary>Light editor colors.</summary>
    public static EditorPalette Light { get; } = new(false);
    /// <summary>Background of the text surface.</summary>
    public Paint Paper { get; init; }
    /// <summary>Default text.</summary>
    public Paint Ink { get; init; }
    /// <summary>Secondary labels and comments.</summary>
    public Paint Muted { get; init; }
    /// <summary>Current line.</summary>
    public Paint Active { get; init; }
    /// <summary>Carets and active labels.</summary>
    public Paint Accent { get; init; }
    /// <summary>Selected text background.</summary>
    public Paint Selection { get; init; }
    /// <summary>Search highlights.</summary>
    public Paint Match { get; init; }
    /// <summary>Errors.</summary>
    public Paint Problem { get; init; }
    /// <summary>Warnings.</summary>
    public Paint Warning { get; init; }
    /// <summary>Informational diagnostics.</summary>
    public Paint Information { get; init; }
    /// <summary>Popup surface.</summary>
    public Paint Surface { get; init; }
    /// <summary>Popup outline.</summary>
    public Paint Edge { get; init; }
    /// <summary>Syntax overrides. Missing kinds use Ink except comments, which use Muted.</summary>
    public ImmutableDictionary<TokenKind, Paint> Tokens { get; init; }

    private EditorPalette(bool dark)
    {
        Paper = ColorOf(dark ? 0x14161C : 0xffffff);
        Ink = ColorOf(dark ? 0xdce2ed : 0x282d3a);
        Active = ColorOf(dark ? 0x1e252d : 0xf0f6f6);
        Muted = ColorOf(dark ? 0x929fae : 0x526175);
        Accent = ColorOf(dark ? 0x61e6bd : 0x008266);
        Selection = ColorOf(dark ? 0x364d70 : 0xbcd9ff);
        Match = ColorOf(dark ? 0x694a27 : 0xffe5a0);
        Problem = ColorOf(dark ? 0xff8292 : 0xb52838);
        Warning = ColorOf(dark ? 0xf3be69 : 0x865000);
        Information = ColorOf(dark ? 0x79bbff : 0x1767a0);
        Surface = ColorOf(dark ? 0x202630 : 0xffffff);
        Edge = ColorOf(dark ? 0x495467 : 0xbecadb);
        var type = ColorOf(dark ? 0x8bc8ff : 0x1f589c);
        Tokens = new Dictionary<TokenKind, Paint>
        {
            [TokenKind.Property] = type,
            [TokenKind.Type] = type,
            [TokenKind.String] = ColorOf(dark ? 0xf5be82 : 0x9c4b00),
            [TokenKind.Number] = ColorOf(dark ? 0xffa096 : 0xad3351),
            [TokenKind.Keyword] = ColorOf(dark ? 0xcda7ff : 0x813fb7),
            [TokenKind.Function] = ColorOf(dark ? 0x68dcc2 : 0x006b5e),
            [TokenKind.Parameter] = ColorOf(dark ? 0xf4c5ea : 0x87345a)
        }.ToImmutableDictionary();
    }

    private static Paint ColorOf(int rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
#if WINDOWS
        brush.Freeze();
        return brush;
#else
        return brush.ToImmutable();
#endif
    }

    internal Paint Token(TokenKind kind) => Tokens.GetValueOrDefault(kind, kind == TokenKind.Comment ? Muted : Ink);
    internal Paint Severity(DiagnosticSeverity severity) => severity switch
    {
        DiagnosticSeverity.Error => Problem, DiagnosticSeverity.Warning => Warning, _ => Information
    };
}
