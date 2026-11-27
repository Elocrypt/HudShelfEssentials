using System;
using System.Collections.Generic;

namespace HudShelf.Essentials.Layout;

/// <summary>
/// One dialog's computed place in the cascade: its top-left in logical
/// (pre-GUI-scale) pixels, plus column and row for diagnostics.
/// </summary>
internal readonly record struct CascadeSlot(double X, double Y, int Column, int Row);

/// <summary>
/// Pure packing math for the spawn-style dialog cascade. No Vintage Story
/// types, so it is unit tested directly.
/// </summary>
/// <remarks>
/// Dialogs stack downward from the anchor using each one's own height and
/// wrap to a new column (left or right, by the widest member of the
/// previous column) when the next one wouldn't fit in the screen height.
/// Three rules keep an over-full screen usable:
/// <list type="bullet">
/// <item>Shift-up: a column that would run off the bottom slides up, never past the top.</item>
/// <item>Gap compression: a column taller than the screen tightens its row gaps toward 0.</item>
/// <item>Viewport clamp: every top-left is finally clamped on-screen, so surplus dialogs
/// pile at the edge (overlapping but clickable) instead of leaving the screen.</item>
/// </list>
/// </remarks>
internal static class CascadeLayout
{
    /// <summary>Vertical gap between stacked dialogs, logical px.</summary>
    internal const double RowGap = 6.0;

    /// <summary>Horizontal gap between columns, logical px.</summary>
    internal const double ColumnGap = 12.0;

    /// <summary>
    /// Pack dialogs of the given sizes. All values are logical px.
    /// </summary>
    /// <param name="widths">Per-dialog widths, in cascade order.</param>
    /// <param name="heights">Per-dialog heights, same order and length as <paramref name="widths"/>.</param>
    /// <param name="anchorX">Top-left X of the cascade anchor.</param>
    /// <param name="anchorY">Top-left Y of the cascade anchor.</param>
    /// <param name="screenW">Screen width.</param>
    /// <param name="screenH">Screen height.</param>
    /// <param name="wrapRight">True to add columns to the right, false to the left.</param>
    /// <param name="slots">Output buffer; cleared and filled with one slot per dialog.</param>
    public static void Pack(
        IReadOnlyList<double> widths, IReadOnlyList<double> heights,
        double anchorX, double anchorY,
        double screenW, double screenH,
        bool wrapRight,
        List<CascadeSlot> slots)
    {
        if (widths.Count != heights.Count)
            throw new ArgumentException("widths and heights must have the same length.");

        slots.Clear();
        var n = widths.Count;
        if (n == 0) return;

        var dirSign = wrapRight ? 1 : -1;
        var columnX = anchorX;
        var column = 0;
        var start = 0;

        while (start < n)
        {
            // Phase 1: take dialogs into this column until the next one
            // would overflow the screen height (always at least one).
            var end = start + 1;
            var colH = heights[start];
            while (end < n && colH + RowGap + heights[end] <= screenH)
            {
                colH += RowGap + heights[end];
                end++;
            }

            // Phase 2: place the column.
            double colMaxW = 0, sumH = 0;
            for (var i = start; i < end; i++)
            {
                if (widths[i] > colMaxW) colMaxW = widths[i];
                sumH += heights[i];
            }

            var gaps = end - start - 1;
            var naturalH = sumH + gaps * RowGap;
            var gap = RowGap;
            double top;
            if (naturalH <= screenH)
            {
                top = Math.Clamp(anchorY, 0, Math.Max(0, screenH - naturalH));
            }
            else
            {
                top = 0;
                if (gaps > 0) gap = Math.Max(0, (screenH - sumH) / gaps);
            }

            var y = top;
            for (var i = start; i < end; i++)
            {
                var x = columnX;
                var yy = y;
                if (screenW > 0 && widths[i] > 0)
                    x = Math.Clamp(x, 0, Math.Max(0, screenW - widths[i]));
                if (screenH > 0 && heights[i] > 0)
                    yy = Math.Clamp(yy, 0, Math.Max(0, screenH - heights[i]));

                slots.Add(new CascadeSlot(x, yy, column, i - start));
                y += heights[i] + gap;
            }

            columnX += dirSign * (colMaxW + ColumnGap);
            column++;
            start = end;
        }
    }
}
