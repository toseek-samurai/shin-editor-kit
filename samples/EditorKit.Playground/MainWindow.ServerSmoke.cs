using Avalonia.Input;
using EditorKit.Core;

namespace EditorKit.Playground;

public sealed partial class MainWindow
{
    private async Task CheckServerAsync(Action<string> save)
    {
        if (serverFiles.Values.FirstOrDefault(s => s.Name == "checkout.ts") is { } checkout)
        {
            ActivateSample(checkout);
            ViewA.Focus();
            var source = checkout.Document.Snapshot;
            var textBuffer = source.GetText();
            var memberOffset = textBuffer.IndexOf("product.title", StringComparison.Ordinal) + "product.".Length;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var items = await checkout.Services!.Completion!.CompleteAsync(new(source, memberOffset), timeout.Token);
            Check(items.Any(i => i.Label == "price") && items.Any(i => i.Label == "title"), "TypeScript product members");
            int function = textBuffer.LastIndexOf("subtotal", StringComparison.Ordinal);
            var signature = await checkout.Services.Signatures!.GetSignatureAsync(source,
                function + "subtotal(".Length, timeout.Token);
            Check(signature?.Label.Contains("quantity") == true, "TypeScript call signature");
            var point = source.GetPoint(function);
            ViewA.Select(point, point);
            Press(ViewA, Key.F12);
            await Until(() => current.Name == "pricing.ts" && ViewA.SelectedText == "subtotal", "TypeScript definition");
            save("typescript-definition");
            Console.WriteLine("TypeScript passed: typed completion, signature and imported definition.");
            return;
        }
        var order = serverFiles.Values.Single(s => s.Name == "order.cpp");
        ActivateSample(order);
        ViewA.Focus();
        var file = order.Document;
        var original = file.Snapshot;
        var text = original.GetText();
        TextPoint At(string marker) => original.GetPoint(text.IndexOf(marker, StringComparison.Ordinal));
        await Until(() => ViewA.Analysis?.Tokens.Any(t => t.Kind == TokenKind.Function) == true, "clangd semantic tokens");
        await Until(() => ViewA.Analysis?.HasDiagnosticReport == true, "clangd publishes versioned reports");
        Check(ViewA.Analysis!.Folds.Any(f => f.FirstLine == 2 && f.LastLine >= 10), "clangd function folding");
        var symbol = At("total");
        ViewA.Select(symbol, symbol);
        Press(ViewA, Key.F2);
        Check(RenameBar.IsVisible, "Open rename panel");
        RenameText.Text = "amount";
        await Until(() => PreviewButton.IsEnabled, "Ready for preview");
        await PreviewAsync();
        Check(InspectionRows.Children.Count == 4 && file.Snapshot == original, "Four proposed edits and no mutation");
        await Task.Delay(100);
        save("clangd-rename");
        DismissInspection();
        ViewA.Focus();

        var argument = At("units);");
        ViewA.Select(argument, argument);
        Press(ViewA, Key.Space, KeyModifiers.Control | KeyModifiers.Shift);
        await Until(() => ViewA.IsSignatureHelpOpen, "clangd signature help");
        Press(ViewA, Key.Escape);
        ViewA.Select(argument, argument with { Column = argument.Column + 5 });
        Type(ViewA, "missingUnits");
        await Until(() => ViewA.HighestDiagnosticSeverity == DiagnosticSeverity.Error, "Versioned clangd error");
        ViewA.Undo();
        await Until(() => ViewA.Analysis is { HasDiagnosticReport: true, Diagnostics.IsEmpty: true },
            "Clear stale diagnostics after undo");

        var member = At("stock");
        ViewA.Select(member, member with { Column = member.Column + 5 });
        Type(ViewA, "sto");
        ViewA.ShowCompletions();
        await Until(() => ViewA.IsCompletionOpen, "clangd completion after didChange");
        Press(ViewA, Key.Enter);
        Check(file.GetText() == text, "clangd property replacement");
        ViewA.Undo();
        ViewA.Undo();
        Check(!file.IsModified, "Return to original C++ source");
        var call = At("subtotal");
        ViewA.Select(call, call);
        Press(ViewA, Key.F12);
        await Until(() => current.Name == "pricing.hpp" && ViewA.SelectedText == "subtotal",
            "clangd cross-file definition");
        Console.WriteLine("clangd passed: tokens, folding, diagnostics, signature, completion, rename preview and cross-file F12.");
    }
}
