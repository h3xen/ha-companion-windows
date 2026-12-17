// SPDX-License-Identifier: AGPL-3.0-only
namespace HaCompanion.Core.Configuration;

/// <summary>Absolute screen-pixel rectangle of a display's work area.</summary>
public readonly record struct WorkArea(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>
/// Where the quick panel sits: <c>X</c>/<c>Y</c> is the open (resting) position, flush with
/// the docked edge; <c>OffX</c>/<c>OffY</c> is the parked position just beyond that edge.
/// The slide animates between the two along a single axis.
/// </summary>
public readonly record struct PanelPlacement(int X, int Y, int Width, int Height, int OffX, int OffY);

/// <summary>
/// Where the quick panel docks and how big it is: the stored values, their normalization
/// (an imported or hand-edited settings.json may carry anything) and the pure geometry
/// derived from a monitor's work area. Lives in Core so the math is unit-tested; the
/// window only feeds it absolute screen pixels.
/// </summary>
/// <remarks>
/// Width is stored in DIP and height as a percentage of the work area, for every edge.
/// The alignment is the position ALONG the docked edge: start = top (left/right docks) or
/// left (top/bottom docks), end = bottom or right.
/// </remarks>
public static class QuickPanelLayout
{
    public const string DockRight = "right";
    public const string DockLeft = "left";
    public const string DockTop = "top";
    public const string DockBottom = "bottom";

    public const string AlignStart = "start";
    public const string AlignCenter = "center";
    public const string AlignEnd = "end";

    /// <summary>
    /// Width bounds in DIP. There is no design maximum: the panel may be as wide as its
    /// display (a top/bottom bar across the whole screen) — the window clamps to the actual
    /// work area at runtime. <see cref="MaxWidthDip"/> only rejects absurd stored values.
    /// </summary>
    public const int MinWidthDip = 320; // must match the Settings width slider minimum
    public const int MaxWidthDip = 7680;
    public const int DefaultWidthDip = 400;

    public const int MinHeightPercent = 20; // must match the Settings height slider bounds
    public const int MaxHeightPercent = 100;
    public const int DefaultHeightPercent = 100;

    /// <summary>Height suggested when switching to a top/bottom dock from (near) full height.</summary>
    public const int HorizontalBarHeightPercent = 50;

    /// <summary>Known edges stay; anything else (incl. unknown/empty) docks right, the default.</summary>
    public static string NormalizeDock(string? value) =>
        value is DockLeft or DockTop or DockBottom ? value : DockRight;

    /// <summary>"start"/"end" stay; anything else centres the panel along its edge.</summary>
    public static string NormalizeAlign(string? value) =>
        value is AlignStart or AlignEnd ? value : AlignCenter;

    /// <summary>Out-of-range widths fall back to the default.</summary>
    public static int NormalizeWidthDip(int value) =>
        value is >= MinWidthDip and <= MaxWidthDip ? value : DefaultWidthDip;

    /// <summary>Out-of-range heights fall back to full height (the pre-setting behaviour).</summary>
    public static int NormalizeHeightPercent(int value) =>
        value is >= MinHeightPercent and <= MaxHeightPercent ? value : DefaultHeightPercent;

    /// <summary>True for the top/bottom docks, where the panel slides vertically.</summary>
    public static bool IsHorizontalBar(string dock) => NormalizeDock(dock) is DockTop or DockBottom;

    /// <summary>Panel height in pixels for a work area, clamped to the allowed percentage range.</summary>
    public static int HeightPx(int workHeight, int heightPercent)
    {
        var pct = Math.Clamp(heightPercent, MinHeightPercent, MaxHeightPercent);
        return Math.Max(1, (int)Math.Round(workHeight * pct / 100.0));
    }

    /// <summary>Converts a pixel height back to the percentage that is stored.</summary>
    public static int HeightPercent(int heightPx, int workHeight) =>
        workHeight <= 0
            ? DefaultHeightPercent
            : Math.Clamp((int)Math.Round(heightPx * 100.0 / workHeight), MinHeightPercent, MaxHeightPercent);

    /// <summary>
    /// Start coordinate of a segment of <paramref name="size"/> px placed along a span
    /// [<paramref name="spanStart"/>, spanStart + <paramref name="spanLength"/>) by
    /// <paramref name="align"/>. Never leaves the span, even for an oversized segment.
    /// </summary>
    public static int AlongPx(int spanStart, int spanLength, int size, string align)
    {
        var s = Math.Clamp(size, 1, Math.Max(1, spanLength));
        return NormalizeAlign(align) switch
        {
            AlignStart => spanStart,
            AlignEnd => spanStart + spanLength - s,
            _ => spanStart + (spanLength - s) / 2,
        };
    }

    /// <summary>Resting and parked positions of a <paramref name="width"/> × <paramref name="height"/> px panel.</summary>
    public static PanelPlacement Place(WorkArea work, int width, int height, string dock, string align)
    {
        switch (NormalizeDock(dock))
        {
            case DockLeft:
            {
                var y = AlongPx(work.Top, work.Height, height, align);
                return new PanelPlacement(work.Left, y, width, height, work.Left - width, y);
            }
            case DockTop:
            {
                var x = AlongPx(work.Left, work.Width, width, align);
                return new PanelPlacement(x, work.Top, width, height, x, work.Top - height);
            }
            case DockBottom:
            {
                var x = AlongPx(work.Left, work.Width, width, align);
                return new PanelPlacement(x, work.Bottom - height, width, height, x, work.Bottom);
            }
            default:
            {
                var y = AlongPx(work.Top, work.Height, height, align);
                return new PanelPlacement(work.Right - width, y, width, height, work.Right, y);
            }
        }
    }

    /// <summary>
    /// Scale that fits a <paramref name="refWidth"/> × <paramref name="refHeight"/> reference
    /// (the full-screen dashboard) entirely into the available area, keeping its proportions —
    /// "contain", like a picture. 0 when either size is degenerate (nothing to fit yet).
    /// </summary>
    public static double FitScale(double availWidth, double availHeight, double refWidth, double refHeight)
    {
        if (availWidth <= 0 || availHeight <= 0 || refWidth <= 0 || refHeight <= 0)
            return 0;
        return Math.Min(availWidth / refWidth, availHeight / refHeight);
    }

    // ----- drag grips -----
    // A dimension measured ACROSS the docked edge (width for left/right, height for top/bottom)
    // has its grip on the inner edge. A dimension measured ALONG the edge has its grip on the
    // free side opposite the alignment (the far side for "start", the near side for "end",
    // the far side for "center", where the panel grows at both ends → twice the cursor travel).

    /// <summary>True when the width grip belongs on the panel's screen-left edge.</summary>
    public static bool WidthGripOnLeft(string dock, string align) => NormalizeDock(dock) switch
    {
        DockRight => true,
        DockLeft => false,
        _ => NormalizeAlign(align) == AlignEnd,
    };

    /// <summary>True when the height grip belongs on the panel's top edge.</summary>
    public static bool HeightGripOnTop(string dock, string align) => NormalizeDock(dock) switch
    {
        DockBottom => true,
        DockTop => false,
        _ => NormalizeAlign(align) == AlignEnd,
    };

    /// <summary>How much the width changes when the width grip moves by <paramref name="dx"/> screen px.</summary>
    public static int WidthGrowth(int dx, string dock, string align)
    {
        var d = NormalizeDock(dock);
        if (d is DockLeft or DockRight || NormalizeAlign(align) != AlignCenter)
            return WidthGripOnLeft(dock, align) ? -dx : dx;
        return 2 * dx;
    }

    /// <summary>How much the height changes when the height grip moves by <paramref name="dy"/> screen px.</summary>
    public static int HeightGrowth(int dy, string dock, string align)
    {
        var d = NormalizeDock(dock);
        if (d is DockTop or DockBottom || NormalizeAlign(align) != AlignCenter)
            return HeightGripOnTop(dock, align) ? -dy : dy;
        return 2 * dy;
    }
}
