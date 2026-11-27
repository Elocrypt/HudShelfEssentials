using HudShelf.Essentials.Layout;

namespace HudShelf.Essentials.Tests;

public sealed class DialogClassifierTests
{
    [Fact]
    public void ToggleHotkey_IsSingleton()
    {
        var kind = DialogClassifier.Classify("inventorydialog", ["GuiDialogInventory", "GuiDialog"]);
        Assert.Equal(DialogKind.Singleton, kind);
    }

    [Fact]
    public void BlockEntitySubclass_IsContainer()
    {
        var kind = DialogClassifier.Classify(null,
            ["GuiDialogBlockEntityInventory", "GuiDialogBlockEntity", "GuiDialogGeneric", "GuiDialog"]);
        Assert.Equal(DialogKind.Container, kind);
    }

    [Fact]
    public void CreatureContents_IsContainer()
    {
        var kind = DialogClassifier.Classify("", ["GuiDialogCreatureContents", "GuiDialog"]);
        Assert.Equal(DialogKind.Container, kind);
    }

    [Fact]
    public void JsonDialog_IsVanilla()
    {
        // World Edit panels: no hotkey, not a container.
        var kind = DialogClassifier.Classify(null, ["GuiJsonDialog", "GuiDialogGeneric", "GuiDialog"]);
        Assert.Equal(DialogKind.Vanilla, kind);
    }

    [Fact]
    public void TypeChain_ExcludesObject()
    {
        var chain = DialogClassifier.TypeChain(typeof(ArgumentException)).ToList();
        Assert.Equal("ArgumentException", chain[0]);
        Assert.DoesNotContain("Object", chain);
    }
}
