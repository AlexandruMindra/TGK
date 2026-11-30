using System;
using SkiaSharp;
using TGK.Client.Platform;

namespace TGK.Client.Controls;

/// <summary>
/// Minimize, maximize/restore and close, drawn at the right end of the custom title bar (<see cref="WindowFrame"/>).
/// The window frame handles their mouse (on Windows it tells the system they are its caption buttons, so the snap layouts
/// on maximize work as in any window; on Linux it takes their clicks before the app) and feeds back hover and press;
/// this control only draws them.
/// Hidden where the system title bar stays and in full screen; the owner lays it out <see cref="PreferredWidth"/> wide.
/// </summary>
public sealed class WindowButtons : Control
{
    /// <summary>Width of one button (Windows' own caption buttons are 46 px wide).</summary>
    public const float ButtonWidth = 46;
    private const float Glyph = 10;

    private bool _shown;

    public WindowButtons()
    {
        Interactive = false; // the frame handles the mouse here (WindowFrame)
        _shown = WindowFrame.ShowsButtons;
        Visible = _shown;
        WindowFrame.Changed += OnFrameChanged;
    }

    /// <summary>The width the buttons need, 0 where they are not shown.</summary>
    public static float PreferredWidth => WindowFrame.ShowsButtons ? 3 * ButtonWidth : 0;

    /// <summary>The button at (x, y) of a <paramref name="width"/> × <paramref name="height"/> button row, or Client.</summary>
    public static TitleBarPart PartAt(float x, float y, float width, float height)
    {
        if (x < 0 || y < 0 || x >= width || y >= height || width <= 0)
            return TitleBarPart.Client;
        float fromRight = width - x;
        return fromRight <= ButtonWidth ? TitleBarPart.Close
            : fromRight <= 2 * ButtonWidth ? TitleBarPart.Maximize
            : fromRight <= 3 * ButtonWidth ? TitleBarPart.Minimize
            : TitleBarPart.Client;
    }

    /// <summary>The button at the window point (x, y) (logical coordinates), or Client when there is none.</summary>
    public TitleBarPart HitTest(float x, float y)
    {
        if (!_shown || !EffectiveVisible)
            return TitleBarPart.Client;
        var r = Transform.Computed;
        return PartAt(x - r.X, y - r.Y, r.Width, r.Height);
    }

    private void OnFrameChanged()
    {
        if (IsDisposed)
        {
            WindowFrame.Changed -= OnFrameChanged;
            return;
        }
        bool shown = WindowFrame.ShowsButtons;
        if (shown != _shown)
        {
            _shown = shown;
            Visible = shown;
            Parent?.InvalidateLayout(); // the owner makes room for them, or takes it back
        }
        InvalidatePaint();
    }

    protected override void Paint(SKCanvas c)
    {
        if (!_shown)
            return;
        float x = W - 3 * ButtonWidth;
        DrawButton(c, TitleBarPart.Minimize, new SKRect(x, 0, x + ButtonWidth, H));
        DrawButton(c, TitleBarPart.Maximize, new SKRect(x + ButtonWidth, 0, x + 2 * ButtonWidth, H));
        DrawButton(c, TitleBarPart.Close, new SKRect(x + 2 * ButtonWidth, 0, W, H));
    }

    private static void DrawButton(SKCanvas c, TitleBarPart part, SKRect r)
    {
        bool hover = WindowFrame.Hovered == part, pressed = hover && WindowFrame.Pressed == part;
        bool close = part == TitleBarPart.Close;
        if (hover || WindowFrame.Pressed == part)
            Gfx.FillRect(c, r, close ? pressed ? Theme.CaptionClosePressed : Theme.CaptionClose : pressed ? Theme.SurfacePressed : Theme.SurfaceHover);
        SKColor color = close && hover ? Theme.TextOnAccent
            : hover ? Theme.TextPrimary
            : WindowFrame.IsActive ? Theme.TextSecondary : Theme.TextMuted;
        float gx = MathF.Round(r.MidX - Glyph / 2f), gy = MathF.Round(r.MidY - Glyph / 2f);
        switch (part)
        {
            case TitleBarPart.Minimize:
                Gfx.Line(c, gx, gy + Glyph / 2f, gx + Glyph, gy + Glyph / 2f, color);
                break;
            case TitleBarPart.Maximize when WindowFrame.IsMaximized:
                // Restore: a window in front of another one.
                Gfx.StrokeRound(c, new SKRect(gx, gy + 2, gx + Glyph - 2, gy + Glyph), 1, color);
                Gfx.Line(c, gx + 2.5f, gy + 2, gx + 2.5f, gy + 0.5f, color);
                Gfx.Line(c, gx + 2, gy + 0.5f, gx + Glyph, gy + 0.5f, color);
                Gfx.Line(c, gx + Glyph - 0.5f, gy, gx + Glyph - 0.5f, gy + Glyph - 2, color);
                Gfx.Line(c, gx + Glyph - 2, gy + Glyph - 2.5f, gx + Glyph, gy + Glyph - 2.5f, color);
                break;
            case TitleBarPart.Maximize:
                Gfx.StrokeRound(c, new SKRect(gx, gy, gx + Glyph, gy + Glyph), 1, color);
                break;
            case TitleBarPart.Close:
                Gfx.Line(c, gx, gy, gx + Glyph, gy + Glyph, color);
                Gfx.Line(c, gx + Glyph, gy, gx, gy + Glyph, color);
                break;
        }
    }
}
