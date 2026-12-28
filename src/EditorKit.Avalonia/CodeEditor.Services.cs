using Avalonia.Input;
using EditorKit.Core;

namespace EditorKit.Avalonia;

public sealed partial class CodeEditor
{
    private readonly LanguageWorker<SignatureHelp?> signatureWorker = new();
    private readonly LanguageWorker<SymbolTargets?> navigationWorker = new();

    /// <summary>Whether the popup currently describes a call.</summary>
    public bool IsSignatureHelpOpen => popup.Signature is not null;

    /// <summary>Ask the current language for a call signature and active parameter at the caret.</summary>
    public void ShowSignatureHelp()
    {
        ClosePopup();
        if (!IsFocused || input.Preedit.Length != 0 || session is not { Selections.Length: 1 } view ||
            Language?.Signatures is not { } provider) return;
        var snapshot = view.Document.Snapshot;
        var ranges = view.Selections;
        int offset = snapshot.GetOffset(Caret);
        signatureWorker.Submit(token => provider.GetSignatureAsync(snapshot, offset, token), help =>
        {
            if (help is null || !IsFocused || session != view || view.Document.Snapshot != snapshot ||
                ranges != view.Selections || Language?.Signatures != provider) return;
            popup.ShowSignature(CaretRect, help);
            InvalidateMeasure();
        }, error => LanguageFailed?.Invoke(error));
    }

    /// <summary>Raised on the UI thread for a target outside this view. The host decides whether to navigate.</summary>
    public event Action<DocumentLocation>? NavigationRequested;

    /// <summary>Navigate locally or ask the host to show a different document.</summary>
    public void NavigateSymbol(bool nextReference = false)
    {
        ClosePopup();
        if (!IsFocused || input.Preedit.Length != 0 || session is not { Selections.Length: 1 } view ||
            Language?.Navigation is not { } provider) return;
        var snapshot = view.Document.Snapshot;
        var ranges = view.Selections;
        int offset = snapshot.GetOffset(view.Start);
        var query = nextReference ? SymbolQuery.References : SymbolQuery.Definition;
        navigationWorker.Submit(token => provider.GetTargetsAsync(snapshot, offset, query, token), targets =>
        {
            if (!IsFocused || session != view || view.Document.Snapshot != snapshot ||
                ranges != view.Selections || Language?.Navigation != provider) return;
            if (SymbolNavigation.TryNavigate(targets, snapshot, offset, nextReference, Select, NavigationRequested)) return;
            popup.ShowInfo(CaretRect, nextReference ? "No references in this document." : "No local definition.");
            InvalidateMeasure();
        }, error => LanguageFailed?.Invoke(error));
    }

    private bool ServiceKey(KeyEventArgs e)
    {
        if (e.Key == Key.F12 && e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift &&
            Language?.Navigation is not null)
        {
            NavigateSymbol(e.KeyModifiers == KeyModifiers.Shift);
            return true;
        }
        if (e.Key == Key.Space && e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) &&
            Language?.Signatures is not null)
        {
            ShowSignatureHelp();
            return true;
        }
        return false;
    }
}
