using TGK.Client.Controls;
using TGK.Client.Platform;
using Xunit;
using static TGK.Client.Platform.WindowFrame;

namespace TGK.Client.Tests;

public class WindowFrameTests
{
    private const int Width = 1200, Border = 8;

    private static FrameHit At(int x, int y, bool maximized, TitleBarPart view = TitleBarPart.Caption) =>
        Classify(x, y, Width, Border, maximized, () => view);

    [Fact]
    public void The_top_border_resizes_a_restored_window_and_its_corners_resize_both_ways()
    {
        Assert.Equal(FrameHit.Top, At(600, 0, maximized: false));
        Assert.Equal(FrameHit.Top, At(600, Border - 1, maximized: false));
        Assert.Equal(FrameHit.TopLeft, At(3, 2, maximized: false));
        Assert.Equal(FrameHit.TopRight, At(Width - 3, 2, maximized: false));
        // Below the border the view decides, also over the window buttons in the top right corner.
        Assert.Equal(FrameHit.Caption, At(600, Border, maximized: false));
        Assert.Equal(FrameHit.Close, At(Width - 3, Border, maximized: false, TitleBarPart.Close));
    }

    [Fact]
    public void A_maximized_window_has_no_top_border_so_its_top_edge_is_title_bar_and_buttons()
    {
        Assert.Equal(FrameHit.Caption, At(600, 0, maximized: true));
        Assert.Equal(FrameHit.Close, At(Width - 1, 0, maximized: true, TitleBarPart.Close)); // the corner closes it
        Assert.Equal(FrameHit.Maximize, At(Width - 60, 0, maximized: true, TitleBarPart.Maximize));
        Assert.Equal(FrameHit.Client, At(40, 0, maximized: true, TitleBarPart.Client)); // e.g. the sidebar toggle
    }

    [Fact]
    public void The_view_is_only_asked_outside_the_resize_border()
    {
        int asked = 0;
        Classify(600, 2, Width, Border, maximized: false, () => { asked++; return TitleBarPart.Caption; });
        Assert.Equal(0, asked);
        Classify(600, 20, Width, Border, maximized: false, () => { asked++; return TitleBarPart.Caption; });
        Assert.Equal(1, asked);
    }

    [Theory]
    [InlineData(299, TitleBarPart.Close)]
    [InlineData(254.5f, TitleBarPart.Close)]
    [InlineData(253, TitleBarPart.Maximize)]
    [InlineData(208.5f, TitleBarPart.Maximize)]
    [InlineData(207, TitleBarPart.Minimize)]
    [InlineData(162.5f, TitleBarPart.Minimize)]
    [InlineData(160, TitleBarPart.Client)] // left of the three buttons
    [InlineData(-1, TitleBarPart.Client)]
    [InlineData(300, TitleBarPart.Client)]
    public void Window_buttons_are_close_maximize_minimize_from_the_right(float x, TitleBarPart expected)
    {
        // A row 300 wide: the three 46 px buttons take its right 138 px.
        Assert.Equal(expected, WindowButtons.PartAt(x, 10, 300, 40));
    }

    [Fact]
    public void Window_buttons_are_nothing_above_or_below_their_row() =>
        Assert.Equal(TitleBarPart.Client, WindowButtons.PartAt(280, 40, 300, 40));

    // Linux: a 1000 × 600 window without decorations, a 5 px resize border inside it and corners 16 px along each edge
    // (the border's width is a parameter; TGK uses ResizeBorder).
    [Theory]
    [InlineData(500, 0, ResizeEdge.Top)]
    [InlineData(500, 4.9, ResizeEdge.Top)]
    [InlineData(500, 5, ResizeEdge.None)] // inside: the app's (or the title bar's)
    [InlineData(500, 599, ResizeEdge.Bottom)]
    [InlineData(0, 300, ResizeEdge.Left)]
    [InlineData(999, 300, ResizeEdge.Right)]
    [InlineData(0, 0, ResizeEdge.TopLeft)]
    [InlineData(15, 2, ResizeEdge.TopLeft)] // along the top edge near the corner
    [InlineData(2, 15, ResizeEdge.TopLeft)] // along the left edge near the corner
    [InlineData(16, 2, ResizeEdge.Top)]
    [InlineData(990, 1, ResizeEdge.TopRight)]
    [InlineData(998, 590, ResizeEdge.BottomRight)]
    [InlineData(3, 598, ResizeEdge.BottomLeft)]
    [InlineData(-1, 300, ResizeEdge.None)] // outside the window
    [InlineData(1000, 300, ResizeEdge.None)]
    public void A_window_without_decorations_resizes_from_a_border_inside_its_edges(double x, double y, ResizeEdge expected) =>
        Assert.Equal(expected, EdgeAt(x, y, 1000, 600, 5, 16));

    [Fact]
    public void The_resize_edges_follow_the_window_managers_numbering()
    {
        // _NET_WM_MOVERESIZE: 0 top-left, clockwise to 7 left (8 is a move).
        Assert.Equal(0, (int)ResizeEdge.TopLeft);
        Assert.Equal(1, (int)ResizeEdge.Top);
        Assert.Equal(3, (int)ResizeEdge.Right);
        Assert.Equal(5, (int)ResizeEdge.Bottom);
        Assert.Equal(7, (int)ResizeEdge.Left);
    }

    [Theory]
    [InlineData(1300, 100, 20, true)]
    [InlineData(1400, 100, 20, true)]
    [InlineData(1401, 100, 20, false)] // too late
    [InlineData(1300, 104, 20, true)]
    [InlineData(1300, 105, 20, false)] // too far
    [InlineData(1300, 100, 25, false)]
    public void A_second_click_on_the_title_bar_is_a_double_click_when_soon_and_close(long nowMs, double x, double y, bool expected) =>
        Assert.Equal(expected, IsDoubleClick(1000, 100, 20, nowMs, x, y, slop: 4));
}
