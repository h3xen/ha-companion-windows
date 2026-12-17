// SPDX-License-Identifier: AGPL-3.0-only
using HaCompanion.Core.Configuration;
using Xunit;

namespace HaCompanion.Core.Tests;

public class QuickPanelLayoutTests
{
    // 1920×1080 display with a 40-px taskbar at the bottom.
    private static readonly WorkArea Work = new(0, 0, 1920, 1040);

    [Theory]
    [InlineData("left", "left")]
    [InlineData("right", "right")]
    [InlineData("top", "top")]
    [InlineData("bottom", "bottom")]
    [InlineData("", "right")]
    [InlineData(null, "right")]
    [InlineData("LEFT", "right")] // stored values are written by the app in lower case
    [InlineData("middle", "right")]
    public void Dock_normalizes_to_a_known_edge(string? stored, string expected) =>
        Assert.Equal(expected, QuickPanelLayout.NormalizeDock(stored));

    [Theory]
    [InlineData("start", "start")]
    [InlineData("end", "end")]
    [InlineData("center", "center")]
    [InlineData("", "center")]
    [InlineData(null, "center")]
    [InlineData("top", "center")]
    public void Align_normalizes_to_a_known_value(string? stored, string expected) =>
        Assert.Equal(expected, QuickPanelLayout.NormalizeAlign(stored));

    [Theory]
    [InlineData(20, 20)]
    [InlineData(75, 75)]
    [InlineData(100, 100)]
    [InlineData(0, 100)]     // missing in an older settings.json → full height, as before
    [InlineData(19, 100)]
    [InlineData(101, 100)]
    [InlineData(-5, 100)]
    public void Height_percent_out_of_range_falls_back_to_full_height(int stored, int expected) =>
        Assert.Equal(expected, QuickPanelLayout.NormalizeHeightPercent(stored));

    [Theory]
    [InlineData(320, 320)]
    [InlineData(900, 900)]
    [InlineData(1920, 1920)]  // a full-width top/bottom bar is a legitimate stored width
    [InlineData(3840, 3840)]
    [InlineData(0, 400)]      // missing / corrupt → default
    [InlineData(319, 400)]
    [InlineData(100000, 400)]
    public void Width_has_no_design_maximum_only_sanity_bounds(int stored, int expected) =>
        Assert.Equal(expected, QuickPanelLayout.NormalizeWidthDip(stored));

    [Fact]
    public void Right_dock_rests_flush_right_and_parks_beyond_it()
    {
        var p = QuickPanelLayout.Place(Work, 400, 1040, "right", "center");
        Assert.Equal((1520, 0), (p.X, p.Y));
        Assert.Equal((1920, 0), (p.OffX, p.OffY));
    }

    [Fact]
    public void Left_dock_rests_flush_left_and_parks_beyond_it()
    {
        // Second monitor to the right of a 1920-px primary: coordinates are absolute.
        var work = new WorkArea(1920, 0, 4480, 1440);
        var p = QuickPanelLayout.Place(work, 500, 1440, "left", "center");
        Assert.Equal((1920, 0), (p.X, p.Y));
        Assert.Equal((1420, 0), (p.OffX, p.OffY)); // entirely left of the work area
    }

    [Fact]
    public void Top_dock_rests_flush_top_and_slides_vertically()
    {
        var p = QuickPanelLayout.Place(Work, 800, 520, "top", "center");
        Assert.Equal((560, 0), (p.X, p.Y));     // (1920 - 800) / 2
        Assert.Equal((560, -520), (p.OffX, p.OffY));
    }

    [Fact]
    public void Bottom_dock_rests_on_the_taskbar_edge_and_parks_below_it()
    {
        var p = QuickPanelLayout.Place(Work, 800, 520, "bottom", "end");
        Assert.Equal((1120, 520), (p.X, p.Y));  // right-aligned, bottom at 1040
        Assert.Equal((1120, 1040), (p.OffX, p.OffY));
    }

    [Theory]
    [InlineData("start", 0)]
    [InlineData("center", 260)]   // (1040 - 520) / 2
    [InlineData("end", 520)]
    public void Side_docks_align_vertically_along_the_edge(string align, int expectedTop)
    {
        var h = QuickPanelLayout.HeightPx(Work.Height, 50);
        Assert.Equal(520, h);
        Assert.Equal(expectedTop, QuickPanelLayout.Place(Work, 400, h, "right", align).Y);
        Assert.Equal(expectedTop, QuickPanelLayout.Place(Work, 400, h, "left", align).Y);
    }

    [Theory]
    [InlineData("start", 0)]
    [InlineData("center", 760)]   // (1920 - 400) / 2
    [InlineData("end", 1520)]
    public void Bar_docks_align_horizontally_along_the_edge(string align, int expectedLeft)
    {
        Assert.Equal(expectedLeft, QuickPanelLayout.Place(Work, 400, 300, "top", align).X);
        Assert.Equal(expectedLeft, QuickPanelLayout.Place(Work, 400, 300, "bottom", align).X);
    }

    [Fact]
    public void An_oversized_panel_never_leaves_the_work_area_along_its_edge()
    {
        Assert.Equal(0, QuickPanelLayout.AlongPx(0, 1000, 5000, "end"));
        Assert.Equal(0, QuickPanelLayout.AlongPx(0, 1000, 5000, "center"));
    }

    [Theory]
    [InlineData(520, 1040, 50)]
    [InlineData(1040, 1040, 100)]
    [InlineData(2000, 1040, 100)] // clamped
    [InlineData(10, 1040, 20)]    // clamped
    [InlineData(500, 0, 100)]     // degenerate work area
    public void Pixel_height_round_trips_to_a_stored_percentage(int px, int workHeight, int expected) =>
        Assert.Equal(expected, QuickPanelLayout.HeightPercent(px, workHeight));

    [Theory]
    // dock, align, grip on left, growth for dx = +10
    [InlineData("right", "center", true, -10)]   // inner edge; dragging left widens
    [InlineData("left", "center", false, 10)]
    [InlineData("top", "start", false, 10)]      // left-aligned bar grows to the right
    [InlineData("top", "end", true, -10)]
    [InlineData("bottom", "center", false, 20)]  // centred bar grows at both ends
    public void Width_grip_sits_on_a_free_edge_and_tracks_the_cursor(string dock, string align, bool onLeft, int growth)
    {
        Assert.Equal(onLeft, QuickPanelLayout.WidthGripOnLeft(dock, align));
        Assert.Equal(growth, QuickPanelLayout.WidthGrowth(10, dock, align));
    }

    [Theory]
    // dock, align, grip on top, growth for dy = +10
    [InlineData("top", "center", false, 10)]     // inner edge of a top bar is its bottom
    [InlineData("bottom", "center", true, -10)]
    [InlineData("right", "start", false, 10)]
    [InlineData("left", "end", true, -10)]
    [InlineData("right", "center", false, 20)]
    public void Height_grip_sits_on_a_free_edge_and_tracks_the_cursor(string dock, string align, bool onTop, int growth)
    {
        Assert.Equal(onTop, QuickPanelLayout.HeightGripOnTop(dock, align));
        Assert.Equal(growth, QuickPanelLayout.HeightGrowth(10, dock, align));
    }

    [Theory]
    // available area, reference (full-screen dashboard) → scale
    [InlineData(1920, 540, 1920, 1080, 0.5)]    // top bar: height-limited
    [InlineData(400, 1040, 1920, 1080, 0.2083)] // side panel: width-limited
    [InlineData(960, 540, 1920, 1080, 0.5)]     // same aspect: exact fit
    [InlineData(0, 540, 1920, 1080, 0)]         // not laid out yet
    [InlineData(960, 540, 0, 1080, 0)]
    public void Fit_scale_contains_the_whole_reference(double aw, double ah, double rw, double rh, double expected)
    {
        var s = QuickPanelLayout.FitScale(aw, ah, rw, rh);
        Assert.Equal(expected, s, 4);
        Assert.True(rw * s <= aw + 1e-9 && rh * s <= ah + 1e-9); // never overflows the panel
    }

    [Theory]
    [InlineData("top", true)]
    [InlineData("bottom", true)]
    [InlineData("left", false)]
    [InlineData("right", false)]
    public void Only_top_and_bottom_are_bars(string dock, bool expected) =>
        Assert.Equal(expected, QuickPanelLayout.IsHorizontalBar(dock));
}
