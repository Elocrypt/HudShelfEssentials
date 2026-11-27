using HudShelf.Essentials.Layout;

namespace HudShelf.Essentials.Tests;

public sealed class CascadeLayoutTests
{
    private const double ScreenW = 1280;
    private const double ScreenH = 720;
    private const double Gap = CascadeLayout.RowGap;

    private static List<CascadeSlot> Pack(double[] w, double[] h, double ax, double ay, bool wrapRight = false)
    {
        var slots = new List<CascadeSlot>();
        CascadeLayout.Pack(w, h, ax, ay, ScreenW, ScreenH, wrapRight, slots);
        return slots;
    }

    [Fact]
    public void Empty_ProducesNoSlots()
    {
        Assert.Empty(Pack([], [], 100, 100));
    }

    [Fact]
    public void SingleDialog_SitsAtAnchor()
    {
        var s = Pack([300], [200], 500, 100);
        Assert.Equal(new CascadeSlot(500, 100, 0, 0), s[0]);
    }

    [Fact]
    public void MixedHeights_StackFlushWithRowGap()
    {
        var s = Pack([300, 300, 300], [100, 250, 80], 500, 50);

        Assert.Equal(50, s[0].Y);
        Assert.Equal(50 + 100 + Gap, s[1].Y);
        Assert.Equal(50 + 100 + Gap + 250 + Gap, s[2].Y);
        Assert.All(s, slot => Assert.Equal(500, slot.X));
        Assert.All(s, slot => Assert.Equal(0, slot.Column));
    }

    [Fact]
    public void ColumnThatWouldRunOffBottom_ShiftsUp()
    {
        // Two 300px dialogs plus a gap = 606px; anchored at y=300 that
        // would end at 906 > 720, so the column slides up to 720 - 606.
        var s = Pack([200, 200], [300, 300], 600, 300);
        Assert.Equal(ScreenH - (600 + Gap), s[0].Y);
    }

    [Fact]
    public void Overflow_WrapsLeftByWidestMember()
    {
        // 400 + 6 + 400 > 720, so the second dialog starts column 1.
        var s = Pack([250, 300], [400, 400], 800, 0);

        Assert.Equal(0, s[0].Column);
        Assert.Equal(1, s[1].Column);
        Assert.Equal(800 - (250 + CascadeLayout.ColumnGap), s[1].X);
    }

    [Fact]
    public void Overflow_WrapsRightWhenConfigured()
    {
        var s = Pack([250, 300], [400, 400], 100, 0, wrapRight: true);
        Assert.Equal(100 + 250 + CascadeLayout.ColumnGap, s[1].X);
    }

    [Fact]
    public void EverySlot_StaysOnScreen()
    {
        // Far more dialog than screen: the clamp keeps every top-left reachable.
        var w = Enumerable.Repeat(400.0, 12).ToArray();
        var h = Enumerable.Repeat(500.0, 12).ToArray();
        var s = Pack(w, h, 1000, 600);

        Assert.All(s, slot =>
        {
            Assert.InRange(slot.X, 0, ScreenW - 400);
            Assert.InRange(slot.Y, 0, ScreenH - 500);
        });
    }

    [Fact]
    public void TallerThanScreen_CompressesGapsToFit()
    {
        // A single dialog taller than the screen: top pinned to 0.
        var s = Pack([300], [900], 100, 200);
        Assert.Equal(0, s[0].Y);
    }

    [Fact]
    public void MismatchedLengths_Throw()
    {
        Assert.Throws<ArgumentException>(() => Pack([1, 2], [1], 0, 0));
    }
}
