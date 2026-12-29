namespace EditorKit.Core;

/// <summary>Actions shared by keyboard bindings, menus and toolbar buttons in native views.</summary>
public enum EditorCommand
{
    /// <summary>Undo a document transaction.</summary>
    Undo,
    /// <summary>Replay an undone transaction.</summary>
    Redo,
    /// <summary>Copy nonempty selections.</summary>
    Copy,
    /// <summary>Copy and remove nonempty selections.</summary>
    Cut,
    /// <summary>Insert text from the system clipboard.</summary>
    Paste,
    /// <summary>Select the whole buffer.</summary>
    SelectAll,
    /// <summary>Duplicate the selected text or current lines.</summary>
    Duplicate,
    /// <summary>Place a caret at the end of each selected line.</summary>
    AddLineCarets,
    /// <summary>Collapse or expand the fold at the caret.</summary>
    ToggleFold,
    /// <summary>Show completions from the current language.</summary>
    Complete,
    /// <summary>Show a call signature.</summary>
    SignatureHelp,
    /// <summary>Show a diagnostic or documentation.</summary>
    Hover,
    /// <summary>Offer a correction at the caret.</summary>
    QuickFix,
    /// <summary>Move to the next issue.</summary>
    NextDiagnostic,
    /// <summary>Move to the previous issue.</summary>
    PreviousDiagnostic,
    /// <summary>Navigate to the declaration.</summary>
    Definition,
    /// <summary>Navigate to a reference.</summary>
    NextReference,
    /// <summary>Format a complete selected fragment or the whole document.</summary>
    Format
}
