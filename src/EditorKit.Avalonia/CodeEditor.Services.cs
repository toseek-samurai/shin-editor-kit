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

    /// <summary>Navigate to the local definition, or cycle through references in this document.</summary>
    public void NavigateSymbol(bool nextReference = false)
    {
        ClosePopup();
        if (!IsFocused || input.Preedit.Length != 0 || session is not { Selections.Length: 1 } view ||
            Language?.Navigation is not { } provider) return;
        var snapshot = view.Document.Snapshot;
        var ranges = view.Selections;
        int offset = snapshot.GetOffset(view.Start);
        navigationWorker.Submit(token => provider.GetTargetsAsync(snapshot, offset, token), targets =>
        {
            if (!IsFocused || session != view || view.Document.Snapshot != snapshot ||
                ranges != view.Selections || Language?.Navigation != provider) return;
            var target = targets?.Definition;
            if (nextReference)
            {
                target = null;
                if (targets is { References.IsDefaultOrEmpty: false })
                {
                    target = targets.References[0];
                    foreach (var reference in targets.References)
                    {
                        if (reference.Start <= offset || reference.Contains(offset)) continue;
                        target = reference;
                        break;
                    }
                }
            }
            if (target is { Length: > 0 } span && span.Fits(snapshot.Length))
            {
                var start = snapshot.GetPoint(span.Start);
                var end = snapshot.GetPoint(span.End);
                if (snapshot.GetOffset(start) == span.Start && snapshot.GetOffset(end) == span.End &&
                    snapshot.Clamp(start) == start && snapshot.Clamp(end) == end)
                {
                    Select(start, end);
                    return;
                }
            }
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
