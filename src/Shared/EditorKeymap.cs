using EditorKit.Core;
#if WINDOWS
using System.Windows.Input;
using Modifiers = System.Windows.Input.ModifierKeys;
namespace EditorKit.Wpf;
#else
using Avalonia.Input;
using Modifiers = Avalonia.Input.KeyModifiers;
namespace EditorKit.Avalonia;
#endif

/// <summary>Per-view gestures. Overrides are exact, including modifiers. Only use on the UI thread.</summary>
public sealed class EditorKeymap
{
    private readonly Dictionary<(Key, Modifiers), EditorCommand> commands = [];
    private readonly Dictionary<(Key, Modifiers), Binding> custom = [];

    internal EditorKeymap(Modifiers primary)
    {
        const Modifiers ctrl = Modifiers.Control;
        const Modifiers shift = Modifiers.Shift;
        Bind(Key.Z, primary, EditorCommand.Undo);
        Bind(Key.Z, primary | shift, EditorCommand.Redo);
        Bind(Key.Y, primary, EditorCommand.Redo);
        Bind(Key.C, primary, EditorCommand.Copy);
        Bind(Key.X, primary, EditorCommand.Cut);
        Bind(Key.V, primary, EditorCommand.Paste);
        Bind(Key.A, primary, EditorCommand.SelectAll);
        Bind(Key.D, primary, EditorCommand.Duplicate);
        Bind(Key.I, Modifiers.Alt | shift, EditorCommand.AddLineCarets);
        Bind(Key.M, ctrl, EditorCommand.ToggleFold);
        Bind(Key.F, Modifiers.Alt | shift, EditorCommand.Format);
        Bind(Key.Space, ctrl, EditorCommand.Complete);
        Bind(Key.Space, ctrl | shift, EditorCommand.SignatureHelp);
        Bind(Key.OemPeriod, ctrl, EditorCommand.QuickFix);
        Bind(Key.OemPeriod, primary, EditorCommand.QuickFix);
        Bind(Key.F1, Modifiers.None, EditorCommand.Hover);
        Bind(Key.F8, Modifiers.None, EditorCommand.NextDiagnostic);
        Bind(Key.F8, shift, EditorCommand.PreviousDiagnostic);
        Bind(Key.F12, Modifiers.None, EditorCommand.Definition);
        Bind(Key.F12, shift, EditorCommand.NextReference);
    }

    /// <summary>Assign or replace one built-in binding without changing other controls.</summary>
    public void Bind(Key key, Modifiers modifiers, EditorCommand command) => commands[(key, modifiers)] = command;

    /// <summary>Remove a built-in binding. Text, movement and popup navigation are native.</summary>
    public bool Unbind(Key key, Modifiers modifiers) => commands.Remove((key, modifiers));

    /// <summary>Temporarily override a gesture. Dispose to expose its built-in binding again.
    /// A replacement supersedes the previous callback. Return false to let the host route the event.</summary>
    public IDisposable Register(Key key, Modifiers modifiers, Func<bool> execute)
    {
        ArgumentNullException.ThrowIfNull(execute);
        custom.GetValueOrDefault((key, modifiers))?.Dispose();
        return custom[(key, modifiers)] = new Binding(this, (key, modifiers), execute);
    }

    private sealed class Binding(EditorKeymap owner, (Key, Modifiers) gesture, Func<bool> execute) : IDisposable
    {
        private EditorKeymap? map = owner;
        private Func<bool>? callback = execute;

        public bool Invoke() => callback?.Invoke() == true;

        public void Dispose()
        {
            map?.custom.Remove(gesture);
            map = null;
            callback = null;
        }
    }

    internal bool? Dispatch(CodeEditor view, Key key, Modifiers modifiers)
    {
        if (custom.TryGetValue((key, modifiers), out var binding)) return binding.Invoke();
        if (commands.TryGetValue((key, modifiers), out var command)) return view.TryExecute(command);
        return null;
    }
}

public sealed partial class CodeEditor
{
    /// <summary>Opt in to pairing (), [] and {} during single-caret typing, never during paste or IME composition.</summary>
    public bool AutoPairBrackets { get; set; }

    /// <summary>View-local shortcuts. Compositions and open popup navigation take precedence.</summary>
    public EditorKeymap Keymap { get; } = new(Shortcut);

    private bool SnippetKey(Key key, Modifiers modifiers)
    {
        if (session?.HasSnippet != true) return false;
        if (key == Key.Escape && modifiers == Modifiers.None) { session.EndSnippet(); return true; }
        if (key != Key.Tab || modifiers is not (Modifiers.None or Modifiers.Shift)) return false;
        if (!session.MoveSnippet(modifiers == Modifiers.Shift)) return false;
        Reveal();
        return true;
    }

    /// <summary>Run the same command as a key press. False means unavailable; asynchronous work may still be pending on true.</summary>
    public bool TryExecute(EditorCommand command)
    {
        if (session is not { } view || IsComposing || !AcceptsCommands) return false;
        var document = view.Document;
        switch (command)
        {
            case EditorCommand.SelectAll: view.Select(default, document.End); break;
            case EditorCommand.Undo when !IsReadOnly && document.CanUndo: view.Undo(); break;
            case EditorCommand.Redo when !IsReadOnly && document.CanRedo: view.Redo(); break;
            case EditorCommand.Duplicate when !IsReadOnly: view.Duplicate(); break;
            case EditorCommand.AddLineCarets: if (!view.AddCaretsToLineEnds()) return false; break;
            case EditorCommand.Copy: Transfer(Key.C); return true;
            case EditorCommand.Cut when !IsReadOnly: Transfer(Key.X); return true;
            case EditorCommand.Paste when !IsReadOnly: Transfer(Key.V); return true;
            case EditorCommand.Format: return RequestFormat();
            case EditorCommand.ToggleFold: return ToggleFold(Caret.Line);
            case EditorCommand.Complete when !IsReadOnly && ActiveLanguage?.Completion is not null &&
                !view.HasSelection && Selections.Length == 1: ShowCompletions(); return true;
            case EditorCommand.SignatureHelp when ActiveLanguage?.Signatures is not null && Selections.Length == 1:
                ShowSignatureHelp();
                return true;
            case EditorCommand.Hover: return ShowHover();
            case EditorCommand.QuickFix: return ShowQuickFix();
            case EditorCommand.NextDiagnostic: return GoToNextDiagnostic();
            case EditorCommand.PreviousDiagnostic: return GoToNextDiagnostic(true);
            case EditorCommand.Definition or EditorCommand.NextReference when ActiveLanguage?.Navigation is not null &&
                Selections.Length == 1:
                NavigateSymbol(command == EditorCommand.NextReference);
                return true;
            default: return false;
        }
        Reveal();
        return true;
    }
}
