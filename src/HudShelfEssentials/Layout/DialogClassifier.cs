using System;
using System.Collections.Generic;

namespace HudShelf.Essentials.Layout;

/// <summary>How the dialog-position layer treats a dialog.</summary>
internal enum DialogKind
{
    /// <summary>Left fully vanilla: no restore, no save, no cascade.</summary>
    Vanilla,

    /// <summary>Hotkey-toggled singleton (inventory, character sheet): restore on open, save on close.</summary>
    Singleton,

    /// <summary>Container dialog (chest, crafting table, looted creature): cascaded.</summary>
    Container,
}

/// <summary>
/// Decides how a dialog is handled from its toggle hotkey and its type
/// hierarchy. Pure string logic, so it is unit tested directly.
/// </summary>
/// <remarks>
/// Only dialogs that are known to be containers are cascaded. The old
/// rule ("no toggle hotkey means spawn-style") also caught generic
/// dialogs such as the World Edit panels (<c>GuiJsonDialog</c>), modded
/// config windows and confirmations; stacking those in a chest column
/// moved them every time they opened.
/// </remarks>
internal static class DialogClassifier
{
    /// <summary>
    /// Base types whose subclasses are block or entity containers. A
    /// dialog whose type chain contains one of these is cascaded.
    /// </summary>
    private static readonly HashSet<string> ContainerBaseTypes = new(StringComparer.Ordinal)
    {
        // Every vanilla block-entity GUI (chests, firepit, quern, barrel,
        // crates, ...) and most modded ones derive from this.
        "GuiDialogBlockEntity",
        // Looted creature / carcass inventories (VSEssentials).
        "GuiDialogCreatureContents",
    };

    /// <summary>
    /// Classify a dialog.
    /// </summary>
    /// <param name="toggleKeyCode">The dialog's <c>ToggleKeyCombinationCode</c>.</param>
    /// <param name="typeChain">
    /// Simple type names from the dialog's own type up to (not including)
    /// <c>object</c>.
    /// </param>
    public static DialogKind Classify(string? toggleKeyCode, IEnumerable<string> typeChain)
    {
        if (!string.IsNullOrEmpty(toggleKeyCode)) return DialogKind.Singleton;

        foreach (var name in typeChain)
        {
            if (ContainerBaseTypes.Contains(name)) return DialogKind.Container;
        }

        return DialogKind.Vanilla;
    }

    /// <summary>
    /// Simple names of <paramref name="type"/> and its base types, most
    /// derived first, excluding <see cref="object"/>.
    /// </summary>
    public static IEnumerable<string> TypeChain(Type type)
    {
        for (var t = type; t != null && t != typeof(object); t = t.BaseType)
        {
            yield return t.Name;
        }
    }
}
