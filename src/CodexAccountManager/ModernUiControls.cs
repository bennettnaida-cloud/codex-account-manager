using System.Collections.Concurrent;
using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace CodexAccountManager;

internal static class UiFontCache
{
    private readonly record struct FontKey(string FamilyName, int SizeHundredths, FontStyle Style, GraphicsUnit Unit);

    private static readonly ConcurrentDictionary<FontKey, Font> Cache = new();
    private static int _exitHooked;

    public static Font Get(
        string familyName,
        float size,
        FontStyle style = FontStyle.Regular,
        GraphicsUnit unit = GraphicsUnit.Point)
    {
        EnsureExitHook();
        var safeFamily = string.IsNullOrWhiteSpace(familyName) ? "Microsoft YaHei UI" : familyName;
        var clampedSize = Math.Max(4F, float.IsFinite(size) ? size : 9F);
        var key = new FontKey(safeFamily, (int)Math.Round(clampedSize * 100F), style, unit);
        return Cache.GetOrAdd(key, static k =>
            new Font(k.FamilyName, k.SizeHundredths / 100F, k.Style, k.Unit));
    }

    public static Font Get(
        FontFamily family,
        float size,
        FontStyle style = FontStyle.Regular,
        GraphicsUnit unit = GraphicsUnit.Point) =>
        Get(family?.Name ?? "Microsoft YaHei UI", size, style, unit);

    private static void EnsureExitHook()
    {
        if (Interlocked.CompareExchange(ref _exitHooked, 1, 0) != 0)
        {
            return;
        }

        Application.ApplicationExit += static (_, _) => DisposeAll();
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => DisposeAll();
    }

    private static void DisposeAll()
    {
        foreach (var key in Cache.Keys)
        {
            if (Cache.TryRemove(key, out var font))
            {
                try
                {
                    font.Dispose();
                }
                catch
                {
                    // Process exit cleanup is best-effort.
                }
            }
        }
    }
}

internal enum ModernButtonGlyph
{
    None,
    AccountSwitch,
    UnifiedHistory,
    StatusCheck,
    QuotaUsage,
    AccountRotation,
    ThemeSettings,
    SystemConfig,
    ProxyManagement,
    Plus,
    Refresh
}

internal interface IBackdropSurface
{
    bool TryPaintBackdropSlice(Graphics graphics, Control target, Rectangle targetClip);
}

internal interface IBackdropPassthrough
{
    bool UseBackdropSurface { get; }
}

internal static class UiDesign
{
    public const int RadiusSmall = 8;
    public const int RadiusMedium = 11;
    public const int RadiusLarge = 16;
    public const int ControlHeight = 42;

    public static Color ResolveParentBackColor(Control control)
    {
        for (var parent = control.Parent; parent != null; parent = parent.Parent)
        {
            if (parent.BackColor.A == 255 && parent.BackColor != Color.Transparent)
            {
                return parent.BackColor;
            }
        }

        return control.BackColor.A == 255 && control.BackColor != Color.Transparent
            ? control.BackColor
            : SystemColors.Control;
    }

    public static bool TryPaintBackdrop(Graphics graphics, Control control, Rectangle targetClip) =>
        TryPaintBackdropFromAncestor(graphics, control, control.Parent, targetClip);

    private static bool TryPaintBackdropFromAncestor(
        Graphics graphics,
        Control target,
        Control? startAncestor,
        Rectangle targetClip)
    {
        for (var parent = startAncestor; parent != null; parent = parent.Parent)
        {
            if (parent is IBackdropSurface surface)
            {
                return surface.TryPaintBackdropSlice(graphics, target, targetClip);
            }

            if (parent is IBackdropPassthrough { UseBackdropSurface: true })
            {
                continue;
            }

            if (parent.BackColor == Color.Transparent || parent.BackColor.A < 255)
            {
                continue;
            }

            return false;
        }

        return false;
    }

    public static void PaintParentBackdrop(Graphics graphics, Control control) =>
        PaintParentBackdrop(graphics, control, control.ClientRectangle);

    public static void PaintParentBackdrop(Graphics graphics, Control control, Rectangle targetClip)
    {
        var clip = targetClip;
        if (clip.Width <= 0 || clip.Height <= 0)
        {
            clip = control.ClientRectangle;
        }
        if (clip.Width <= 0 || clip.Height <= 0)
        {
            return;
        }

        if (control.Parent is RoundedPanel parentPanel &&
            parentPanel.Width > 1 &&
            parentPanel.Height > 1)
        {
            var opacity = parentPanel.SurfaceOpacity;
            var fillBack = parentPanel.EffectiveBackColor;
            var fillGradient = parentPanel.EffectiveGradientColor;
            var useParentGradient = parentPanel.UseGradient &&
                                    (!parentPanel.ShowStarfield || parentPanel.HeaderAmbientSkyOnly) &&
                                    fillGradient.A > 0 &&
                                    parentPanel.Width > 2 &&
                                    parentPanel.Height > 2;
            var effectiveAlpha = opacity < 255 ? opacity : fillBack.A;

            if (effectiveAlpha < 255)
            {
                if (!TryPaintBackdropFromAncestor(graphics, control, parentPanel.Parent, clip))
                {
                    var fallback = ResolveParentBackColor(parentPanel);
                    using var fallbackBrush = new SolidBrush(Color.FromArgb(255, fallback));
                    graphics.FillRectangle(fallbackBrush, clip);
                }
            }

            if (effectiveAlpha > 0)
            {
                var prevSmoothing = graphics.SmoothingMode;
                var prevPixelOffset = graphics.PixelOffsetMode;
                graphics.SmoothingMode = SmoothingMode.None;
                graphics.PixelOffsetMode = PixelOffsetMode.Half;
                try
                {
                    var startColor = Color.FromArgb(effectiveAlpha, fillBack.R, fillBack.G, fillBack.B);
                    if (useParentGradient)
                    {
                        var endAlpha = opacity < 255 ? opacity : fillGradient.A;
                        var endColor = Color.FromArgb(endAlpha, fillGradient.R, fillGradient.G, fillGradient.B);
                        var inset = parentPanel.Radius > 0 ? 0.75F : 0F;
                        var parentGradientBounds = new RectangleF(
                            inset - control.Left,
                            inset - control.Top,
                            Math.Max(1F, parentPanel.Width - (inset * 2F)),
                            Math.Max(1F, parentPanel.Height - (inset * 2F)));
                        using var gradient = new LinearGradientBrush(
                            parentGradientBounds,
                            startColor,
                            endColor,
                            LinearGradientMode.Horizontal);
                        graphics.FillRectangle(gradient, clip);
                    }
                    else
                    {
                        using var solid = new SolidBrush(startColor);
                        graphics.FillRectangle(solid, clip);
                    }
                }
                finally
                {
                    graphics.PixelOffsetMode = prevPixelOffset;
                    graphics.SmoothingMode = prevSmoothing;
                }
            }
            return;
        }

        if (TryPaintBackdrop(graphics, control, clip))
        {
            return;
        }

        var backdrop = ResolveParentBackColor(control);
        var fallbackPrevSmoothing = graphics.SmoothingMode;
        var fallbackPrevPixelOffset = graphics.PixelOffsetMode;
        graphics.SmoothingMode = SmoothingMode.None;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        try
        {
            using var brush = new SolidBrush(Color.FromArgb(255, backdrop.R, backdrop.G, backdrop.B));
            graphics.FillRectangle(brush, clip);
        }
        finally
        {
            graphics.PixelOffsetMode = fallbackPrevPixelOffset;
            graphics.SmoothingMode = fallbackPrevSmoothing;
        }
    }

    public static Color Blend(Color from, Color to, float amount)
    {
        amount = Math.Clamp(amount, 0F, 1F);
        return Color.FromArgb(
            (int)Math.Round(from.A + ((to.A - from.A) * amount)),
            (int)Math.Round(from.R + ((to.R - from.R) * amount)),
            (int)Math.Round(from.G + ((to.G - from.G) * amount)),
            (int)Math.Round(from.B + ((to.B - from.B) * amount)));
    }

    public static Rectangle CenterTextVertically(Graphics graphics, string text, Font font, Rectangle bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return Rectangle.Empty;
        }

        var measured = TextRenderer.MeasureText(
            graphics,
            string.IsNullOrEmpty(text) ? " " : text,
            font,
            new Size(Math.Max(1, bounds.Width), int.MaxValue),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        var height = Math.Min(bounds.Height, Math.Max(1, measured.Height));
        return new Rectangle(
            bounds.Left,
            bounds.Top + ((bounds.Height - height) / 2),
            bounds.Width,
            height);
    }

    public static GraphicsPath CreateRoundedPath(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return path;
        }

        var diameter = Math.Min(Math.Min(radius * 2F, bounds.Width), bounds.Height);
        if (diameter <= 1F)
        {
            path.AddRectangle(bounds);
            return path;
        }

        var arc = new RectangleF(bounds.X, bounds.Y, diameter, diameter);
        path.AddArc(arc, 180F, 90F);
        arc.X = bounds.Right - diameter;
        path.AddArc(arc, 270F, 90F);
        arc.Y = bounds.Bottom - diameter;
        path.AddArc(arc, 0F, 90F);
        arc.X = bounds.Left;
        path.AddArc(arc, 90F, 90F);
        path.CloseFigure();
        return path;
    }
}

internal sealed class ModernButton : Button
{
    private bool _hovered;
    private bool _pressed;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Radius { get; set; } = UiDesign.RadiusMedium;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BaseBackColor { get; set; } = Color.RoyalBlue;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color HoverBackColor { get; set; } = Color.CornflowerBlue;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color PressedBackColor { get; set; } = Color.MidnightBlue;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = Color.Transparent;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color TextColor { get; set; } = Color.White;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color DisabledBackColor { get; set; } = Color.LightGray;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color DisabledTextColor { get; set; } = Color.Gray;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FocusColor { get; set; } = Color.Transparent;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color AccentColor { get; set; } = Color.Transparent;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color GradientBackColor { get; set; } = Color.Transparent;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color ShadowColor { get; set; } = Color.Transparent;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color IconTileColor { get; set; } = Color.Transparent;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color IconTileBorderColor { get; set; } = Color.Transparent;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowAccent { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowIconTile { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UseSurfaceSheen { get; set; } = true;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string IconText { get; set; } = string.Empty;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public ModernButtonGlyph IconGlyph { get; set; } = ModernButtonGlyph.None;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int IconWidth { get; set; } = 30;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool AutoShrinkText { get; set; } = true;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool AllowMultilineText { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public float MinimumFontSize { get; set; } = 7.2F;

    public ModernButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        UseMnemonic = false;
        Cursor = Cursors.Hand;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.SupportsTransparentBackColor |
            ControlStyles.Selectable,
            true);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        _hovered = true;
        Invalidate();
        base.OnMouseEnter(e);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        _hovered = false;
        _pressed = false;
        Invalidate();
        base.OnMouseLeave(e);
    }

    protected override void OnMouseDown(MouseEventArgs mevent)
    {
        if (mevent.Button == MouseButtons.Left)
        {
            _pressed = true;
            Invalidate();
        }

        base.OnMouseDown(mevent);
    }

    protected override void OnMouseUp(MouseEventArgs mevent)
    {
        _pressed = false;
        Invalidate();
        base.OnMouseUp(mevent);
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        Invalidate();
        base.OnEnabledChanged(e);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        Invalidate();
        base.OnGotFocus(e);
    }

    protected override void OnLostFocus(EventArgs e)
    {
        _pressed = false;
        Invalidate();
        base.OnLostFocus(e);
    }

    protected override void OnKeyDown(KeyEventArgs kevent)
    {
        if (kevent.KeyCode is Keys.Space or Keys.Enter)
        {
            _pressed = true;
            Invalidate();
        }

        base.OnKeyDown(kevent);
    }

    protected override void OnKeyUp(KeyEventArgs kevent)
    {
        _pressed = false;
        Invalidate();
        base.OnKeyUp(kevent);
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // AllPaintingInWmPaint + UserPaint: OnPaint paints the full surface including outer corners.
    }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        if (Width <= 1 || Height <= 1)
        {
            return;
        }

        var graphics = pevent.Graphics;
        UiDesign.PaintParentBackdrop(graphics, this);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

        var fill = !Enabled
            ? DisabledBackColor
            : _pressed
                ? PressedBackColor
                : _hovered
                    ? HoverBackColor
                    : BaseBackColor;
        var textColor = Enabled ? TextColor : DisabledTextColor;
        var bounds = new RectangleF(0.75F, 0.75F, Math.Max(1F, Width - 1.5F), Math.Max(1F, Height - 1.5F));
        using var path = UiDesign.CreateRoundedPath(bounds, Radius);
        if (Enabled && ShadowColor.A > 0)
        {
            var shadowBounds = bounds;
            shadowBounds.Offset(0F, 1.4F);
            shadowBounds.Height = Math.Max(1F, shadowBounds.Height - 1.4F);
            using var shadowPath = UiDesign.CreateRoundedPath(shadowBounds, Radius);
            using var shadowBrush = new SolidBrush(ShadowColor);
            graphics.FillPath(shadowBrush, shadowPath);
        }
        var topFill = Enabled && UseSurfaceSheen
            ? UiDesign.Blend(
                fill,
                Color.White,
                fill.GetBrightness() < 0.45F ? 0.075F : 0.035F)
            : fill;
        using (var brush = new LinearGradientBrush(bounds, topFill, fill, 90F))
        {
            graphics.FillPath(brush, path);
        }

        if (Enabled && GradientBackColor.A > 0)
        {
            var overlayAlpha = Math.Clamp(
                GradientBackColor.A + (_hovered ? 22 : 0) - (_pressed ? 10 : 0),
                0,
                255);
            var overlayStart = Color.FromArgb(
                0,
                GradientBackColor.R,
                GradientBackColor.G,
                GradientBackColor.B);
            var overlayEnd = Color.FromArgb(
                overlayAlpha,
                GradientBackColor.R,
                GradientBackColor.G,
                GradientBackColor.B);
            using var overlay = new LinearGradientBrush(bounds, overlayStart, overlayEnd, 0F);
            graphics.FillPath(overlay, path);
        }

        if (Enabled && UseSurfaceSheen)
        {
            var highlightBounds = RectangleF.Inflate(bounds, -1.25F, -1.25F);
            highlightBounds.Height = Math.Max(1F, highlightBounds.Height - 1F);
            using var highlightPath = UiDesign.CreateRoundedPath(highlightBounds, Math.Max(2, Radius - 1));
            using var highlightPen = new Pen(Color.FromArgb(
                fill.GetBrightness() < 0.45F ? 34 : 54,
                Color.White), 1F);
            graphics.DrawPath(highlightPen, highlightPath);
        }

        if (BorderColor.A > 0)
        {
            var effectiveBorder = Enabled && _hovered && FocusColor.A > 0
                ? UiDesign.Blend(BorderColor, FocusColor, 0.34F)
                : BorderColor;
            using var borderPen = new Pen(effectiveBorder, 1F);
            graphics.DrawPath(borderPen, path);
        }

        if (ShowAccent && AccentColor.A > 0)
        {
            using var accentBrush = new SolidBrush(AccentColor);
            graphics.FillRoundedRectangle(accentBrush, new RectangleF(4F, 10F, 3F, Math.Max(8F, Height - 20F)), 1.5F);
        }

        var horizontalPadding = Math.Max(10, Math.Max(Padding.Left, Padding.Right));
        var content = Rectangle.Inflate(ClientRectangle, -horizontalPadding, -2);
        if (_pressed)
        {
            content.Offset(0, 1);
        }
        var flags = TextFormatFlags.VerticalCenter |
                    TextFormatFlags.NoPadding |
                    TextFormatFlags.NoPrefix;
        flags |= AllowMultilineText
            ? TextFormatFlags.WordBreak
            : TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        flags |= TextAlign switch
        {
            ContentAlignment.MiddleLeft or ContentAlignment.TopLeft or ContentAlignment.BottomLeft => TextFormatFlags.Left,
            ContentAlignment.MiddleRight or ContentAlignment.TopRight or ContentAlignment.BottomRight => TextFormatFlags.Right,
            _ => TextFormatFlags.HorizontalCenter
        };

        var hasIcon = IconGlyph != ModernButtonGlyph.None || !string.IsNullOrEmpty(IconText);
        if (hasIcon && IconWidth > 0)
        {
            var iconRect = new Rectangle(content.Left, content.Top, IconWidth, content.Height);
            if (ShowIconTile && IconTileColor.A > 0)
            {
                var tileSize = Math.Min(28, Math.Max(22, content.Height - 4));
                var tileBounds = new RectangleF(
                    iconRect.Left + Math.Max(0F, (iconRect.Width - tileSize) / 2F),
                    iconRect.Top + Math.Max(0F, (iconRect.Height - tileSize) / 2F),
                    tileSize,
                    tileSize);
                using var tilePath = UiDesign.CreateRoundedPath(tileBounds, 8F);
                using var tileBrush = new SolidBrush(IconTileColor);
                graphics.FillPath(tileBrush, tilePath);
                if (IconTileBorderColor.A > 0)
                {
                    using var tilePen = new Pen(IconTileBorderColor, 1F);
                    graphics.DrawPath(tilePen, tilePath);
                }
            }

            if (IconGlyph != ModernButtonGlyph.None)
            {
                DrawVectorGlyph(graphics, IconGlyph, iconRect, textColor);
            }
            else
            {
                var iconFont = UiFontCache.Get(Font.FontFamily, Math.Max(9F, Font.Size + 1F), FontStyle.Regular);
                var centeredIconRect = UiDesign.CenterTextVertically(graphics, IconText, iconFont, iconRect);
                TextRenderer.DrawText(graphics, IconText, iconFont, centeredIconRect, textColor,
                    TextFormatFlags.SingleLine |
                    TextFormatFlags.HorizontalCenter |
                    TextFormatFlags.VerticalCenter |
                    TextFormatFlags.NoPadding |
                    TextFormatFlags.NoPrefix);
            }

            content.X += IconWidth + 8;
            content.Width = Math.Max(1, content.Width - IconWidth - 8);
            flags &= ~TextFormatFlags.HorizontalCenter;
            flags |= TextFormatFlags.Left;
        }

        var textFont = Font;
        if (AutoShrinkText && !string.IsNullOrEmpty(Text) && content.Width > 0)
        {
            var measured = TextRenderer.MeasureText(
                graphics,
                Text,
                Font,
                new Size(int.MaxValue, Math.Max(1, content.Height)),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            if (measured.Width > content.Width)
            {
                var size = Math.Max(MinimumFontSize, Font.Size * content.Width / measured.Width * 0.94F);
                if (size < Font.Size - 0.05F)
                {
                    textFont = UiFontCache.Get(Font.FontFamily, size, Font.Style, GraphicsUnit.Point);
                }
            }
        }

        var textBounds = UiDesign.CenterTextVertically(graphics, Text, textFont, content);
        if (AllowMultilineText)
        {
            var measured = TextRenderer.MeasureText(
                graphics,
                string.IsNullOrEmpty(Text) ? " " : Text,
                textFont,
                new Size(Math.Max(1, content.Width), int.MaxValue),
                TextFormatFlags.WordBreak |
                TextFormatFlags.NoPadding |
                TextFormatFlags.NoPrefix);
            var measuredHeight = Math.Min(content.Height, Math.Max(1, measured.Height));
            textBounds = new Rectangle(
                content.Left,
                content.Top + ((content.Height - measuredHeight) / 2),
                content.Width,
                measuredHeight);
        }
        TextRenderer.DrawText(graphics, Text, textFont, textBounds, textColor, flags);

        if (Focused && ShowFocusCues && FocusColor.A > 0)
        {
            var focusBounds = RectangleF.Inflate(bounds, -2.5F, -2.5F);
            using var focusPath = UiDesign.CreateRoundedPath(focusBounds, Math.Max(2, Radius - 2));
            using var focusPen = new Pen(FocusColor, 1F) { DashStyle = DashStyle.Dot };
            graphics.DrawPath(focusPen, focusPath);
        }
    }

    private void DrawVectorGlyph(Graphics graphics, ModernButtonGlyph glyph, Rectangle iconRect, Color color)
    {
        var scale = Math.Max(1F, DeviceDpi / 96F);
        var size = Math.Min(13.5F * scale, Math.Max(11F, Math.Min(iconRect.Width, iconRect.Height) * 0.56F));
        var cx = iconRect.Left + (iconRect.Width / 2F);
        var cy = iconRect.Top + (iconRect.Height / 2F);
        var r = size / 2F;
        using var pen = new Pen(color, Math.Max(1.45F, 1.4F * scale))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        using var brush = new SolidBrush(color);

        switch (glyph)
        {
            case ModernButtonGlyph.AccountSwitch:
                // Opposing horizontal swap arrows
                var topY = cy - (r * 0.42F);
                var botY = cy + (r * 0.42F);
                graphics.DrawLine(pen, cx - (r * 0.78F), topY, cx + (r * 0.78F), topY);
                graphics.DrawLines(pen,
                [
                    new PointF(cx + (r * 0.34F), topY - (r * 0.36F)),
                    new PointF(cx + (r * 0.78F), topY),
                    new PointF(cx + (r * 0.34F), topY + (r * 0.36F))
                ]);
                graphics.DrawLine(pen, cx + (r * 0.78F), botY, cx - (r * 0.78F), botY);
                graphics.DrawLines(pen,
                [
                    new PointF(cx - (r * 0.34F), botY - (r * 0.36F)),
                    new PointF(cx - (r * 0.78F), botY),
                    new PointF(cx - (r * 0.34F), botY + (r * 0.36F))
                ]);
                break;

            case ModernButtonGlyph.UnifiedHistory:
                // Clean clock dial with hands
                var dial = new RectangleF(cx - (r * 0.86F), cy - (r * 0.86F), r * 1.72F, r * 1.72F);
                graphics.DrawEllipse(pen, dial);
                graphics.DrawLines(pen,
                [
                    new PointF(cx, cy - (r * 0.48F)),
                    new PointF(cx, cy),
                    new PointF(cx + (r * 0.40F), cy + (r * 0.24F))
                ]);
                break;

            case ModernButtonGlyph.StatusCheck:
                // Crisp checkmark inside subtle ring
                var ring = new RectangleF(cx - (r * 0.86F), cy - (r * 0.86F), r * 1.72F, r * 1.72F);
                graphics.DrawEllipse(pen, ring);
                graphics.DrawLines(pen,
                [
                    new PointF(cx - (r * 0.40F), cy + (r * 0.02F)),
                    new PointF(cx - (r * 0.10F), cy + (r * 0.34F)),
                    new PointF(cx + (r * 0.44F), cy - (r * 0.30F))
                ]);
                break;

            case ModernButtonGlyph.QuotaUsage:
                // Three ascending usage bars
                var baseLine = cy + (r * 0.74F);
                var barPenWidth = Math.Max(2F, 1.85F * scale);
                using (var barPen = new Pen(color, barPenWidth) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                {
                    graphics.DrawLine(barPen, cx - (r * 0.58F), baseLine, cx - (r * 0.58F), cy + (r * 0.06F));
                    graphics.DrawLine(barPen, cx, baseLine, cx, cy - (r * 0.32F));
                    graphics.DrawLine(barPen, cx + (r * 0.58F), baseLine, cx + (r * 0.58F), cy - (r * 0.74F));
                }
                break;

            case ModernButtonGlyph.AccountRotation:
            case ModernButtonGlyph.Refresh:
                // Clean circular arrow
                var arcRect = new RectangleF(cx - (r * 0.82F), cy - (r * 0.82F), r * 1.64F, r * 1.64F);
                graphics.DrawArc(pen, arcRect, -45F, 290F);
                var tipX = cx + (r * 0.58F);
                var tipY = cy - (r * 0.58F);
                graphics.DrawLines(pen,
                [
                    new PointF(tipX - (r * 0.40F), tipY - (r * 0.08F)),
                    new PointF(tipX, tipY),
                    new PointF(tipX - (r * 0.04F), tipY + (r * 0.42F))
                ]);
                break;

            case ModernButtonGlyph.ThemeSettings:
                // Half-filled contrast disc
                var disc = new RectangleF(cx - (r * 0.84F), cy - (r * 0.84F), r * 1.68F, r * 1.68F);
                graphics.DrawEllipse(pen, disc);
                graphics.FillPie(brush, disc, -90F, 180F);
                break;

            case ModernButtonGlyph.SystemConfig:
                // Clean 6-tooth gear ring
                var outerR = r * 0.86F;
                var innerR = r * 0.52F;
                for (var i = 0; i < 6; i++)
                {
                    var angle = i * MathF.PI / 3F;
                    var cos = MathF.Cos(angle);
                    var sin = MathF.Sin(angle);
                    graphics.DrawLine(
                        pen,
                        cx + (cos * innerR),
                        cy + (sin * innerR),
                        cx + (cos * outerR),
                        cy + (sin * outerR));
                }
                var hub = new RectangleF(cx - innerR, cy - innerR, innerR * 2F, innerR * 2F);
                graphics.DrawEllipse(pen, hub);
                break;

            case ModernButtonGlyph.ProxyManagement:
                // Network relay globe
                var globe = new RectangleF(cx - (r * 0.84F), cy - (r * 0.84F), r * 1.68F, r * 1.68F);
                var meridian = new RectangleF(cx - (r * 0.40F), cy - (r * 0.84F), r * 0.80F, r * 1.68F);
                graphics.DrawEllipse(pen, globe);
                graphics.DrawEllipse(pen, meridian);
                graphics.DrawLine(pen, cx - (r * 0.80F), cy, cx + (r * 0.80F), cy);
                break;

            case ModernButtonGlyph.Plus:
                graphics.DrawLine(pen, cx - (r * 0.68F), cy, cx + (r * 0.68F), cy);
                graphics.DrawLine(pen, cx, cy - (r * 0.68F), cx, cy + (r * 0.68F));
                break;
        }
    }
}

internal sealed class ModernToggleSwitch : CheckBox
{
    private bool _hovered;

    internal static (RectangleF Track, RectangleF Knob) CalculateGeometry(
        Size size, float dpiScale, bool hasText, bool isChecked)
    {
        dpiScale = Math.Max(1F, dpiScale);
        // DPI-scaled minimums cannot exceed an explicitly sized control. Otherwise
        // a 56px toggle at 175% DPI starts at a negative X and clips the off knob.
        var padding = Math.Min(6F * dpiScale, Math.Max(1F, size.Width / 10F));
        var availableWidth = Math.Max(1F, size.Width - 2F * padding);
        var desiredWidth = Math.Clamp(hasText ? size.Width / 3F : availableWidth,
            38F * dpiScale, 46F * dpiScale);
        var width = Math.Min(availableWidth, desiredWidth);
        var availableHeight = Math.Max(1F, size.Height - 4F);
        var height = Math.Min(Math.Min(availableHeight, width / 1.8F),
            Math.Clamp(size.Height - 10F * dpiScale, 20F * dpiScale, 24F * dpiScale));
        var track = new RectangleF(size.Width - padding - width, (size.Height - height) / 2F, width, height);
        var inset = Math.Min(height / 4F, 2.5F * dpiScale);
        var diameter = height - 2F * inset;
        var knob = new RectangleF(isChecked ? track.Right - inset - diameter : track.Left + inset,
            track.Top + inset, diameter, diameter);
        return (track, knob);
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color OnTrackColor { get; set; } = Color.SeaGreen;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color OffTrackColor { get; set; } = Color.Gray;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color KnobColor { get; set; } = Color.White;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color TextColor { get; set; } = Color.Black;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = Color.Transparent;

    /// <summary>
    /// Keeps the compact toggle readable when its label is wider than the text
    /// column. Fingerprint forwarding uses the complete label rather than an
    /// ellipsis; other compact toggles retain the historical ellipsis behavior.
    /// </summary>
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UseTextEllipsis { get; set; } = true;

    public ModernToggleSwitch()
    {
        AutoSize = false;
        Text = "指纹透传";
        Cursor = Cursors.Hand;
        TextAlign = ContentAlignment.MiddleLeft;
        UseMnemonic = false;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.SupportsTransparentBackColor |
            ControlStyles.Selectable,
            true);
    }

    protected override void OnMouseEnter(EventArgs eventArgs)
    {
        _hovered = true;
        Invalidate();
        base.OnMouseEnter(eventArgs);
    }

    protected override void OnMouseLeave(EventArgs eventArgs)
    {
        _hovered = false;
        Invalidate();
        base.OnMouseLeave(eventArgs);
    }

    protected override void OnCheckedChanged(EventArgs eventArgs)
    {
        Invalidate();
        base.OnCheckedChanged(eventArgs);
    }

    protected override void OnEnabledChanged(EventArgs eventArgs)
    {
        Invalidate();
        base.OnEnabledChanged(eventArgs);
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // AllPaintingInWmPaint + UserPaint: OnPaint paints the parent backdrop and toggle cleanly.
    }

    protected override void OnPaint(PaintEventArgs eventArgs)
    {
        if (Width <= 1 || Height <= 1)
        {
            return;
        }

        var graphics = eventArgs.Graphics;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var effectiveBack = BackColor.A == 255 && BackColor != Color.Transparent
            ? BackColor
            : UiDesign.ResolveParentBackColor(this);
        if (BackColor.A < 255 || BackColor == Color.Transparent)
        {
            UiDesign.PaintParentBackdrop(graphics, this);
        }
        else
        {
            graphics.Clear(effectiveBack);
        }

        var dpiScale = Math.Max(1F, DeviceDpi / 96F);
        var (track, knob) = CalculateGeometry(ClientSize, dpiScale, !string.IsNullOrEmpty(Text), Checked);
        var textBounds = new Rectangle(
            7,
            0,
            Math.Max(1, (int)Math.Floor(track.Left) - 13),
            Height);
        var textColor = Enabled
            ? TextColor
            : UiDesign.Blend(TextColor, effectiveBack, 0.48F);
        var textFlags = TextFormatFlags.Left |
                        TextFormatFlags.VerticalCenter |
                        TextFormatFlags.SingleLine |
                        TextFormatFlags.NoPrefix |
                        (UseTextEllipsis ? TextFormatFlags.EndEllipsis : TextFormatFlags.NoClipping);
        TextRenderer.DrawText(
            graphics,
            Text,
            Font,
            textBounds,
            textColor,
            textFlags);

        var trackColor = Checked ? OnTrackColor : OffTrackColor;
        if (_hovered && Enabled)
        {
            trackColor = UiDesign.Blend(trackColor, Color.White, 0.10F);
        }
        if (!Enabled)
        {
            trackColor = UiDesign.Blend(trackColor, effectiveBack, 0.45F);
        }
        using (var trackPath = UiDesign.CreateRoundedPath(track, track.Height / 2F))
        using (var trackBrush = new SolidBrush(trackColor))
        using (var trackPen = new Pen(BorderColor, 1F))
        {
            graphics.FillPath(trackBrush, trackPath);
            if (BorderColor.A > 0)
            {
                graphics.DrawPath(trackPen, trackPath);
            }
        }

        using (var knobBrush = new SolidBrush(KnobColor))
        {
            graphics.FillEllipse(knobBrush, knob);
        }

        if (Focused && ShowFocusCues)
        {
            var focus = Rectangle.Inflate(ClientRectangle, -2, -2);
            ControlPaint.DrawFocusRectangle(graphics, focus, TextColor, effectiveBack);
        }
    }
}

internal sealed class ModernInputShell : Panel
{
    private readonly Control _input;
    private bool _focused;
    private bool _layingOutInput;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int Radius { get; set; } = UiDesign.RadiusSmall;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillColor { get; set; } = Color.White;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color BorderColor { get; set; } = Color.LightGray;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FocusBorderColor { get; set; } = Color.RoyalBlue;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color GlyphColor { get; set; } = Color.Gray;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowSearchGlyph { get; }

    private bool _clearHovered;

    public ModernInputShell(Control input, bool showSearchGlyph = false)
    {
        _input = input;
        ShowSearchGlyph = showSearchGlyph;
        Height = UiDesign.ControlHeight;
        Padding = new Padding(showSearchGlyph ? 42 : 14, 9, 12, 8);
        Margin = Padding.Empty;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.SupportsTransparentBackColor,
            true);

        if (input.Parent != null)
        {
            input.Parent.Controls.Remove(input);
        }

        input.Dock = DockStyle.None;
        input.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        input.Margin = Padding.Empty;
        if (input is TextBox textBox)
        {
            textBox.BorderStyle = BorderStyle.None;
            textBox.HandleCreated += (_, _) => ApplyTextBoxMargins(textBox);
            if (!textBox.Multiline)
            {
                textBox.AutoSize = true;
            }
            if (showSearchGlyph)
            {
                textBox.TextChanged += (_, _) =>
                {
                    LayoutInput();
                    Invalidate();
                };
                textBox.KeyDown += (_, kevent) =>
                {
                    if (kevent.KeyCode == Keys.Escape && !string.IsNullOrEmpty(textBox.Text))
                    {
                        textBox.Clear();
                        kevent.SuppressKeyPress = true;
                        kevent.Handled = true;
                    }
                };
            }
        }
        else if (input is ComboBox comboBox)
        {
            comboBox.FlatStyle = FlatStyle.Flat;
        }

        input.GotFocus += (_, _) => SetFocused(true);
        input.LostFocus += (_, _) => SetFocused(false);
        input.FontChanged += (_, _) => PerformLayout();
        Controls.Add(input);
        LayoutInput();
    }

    private bool ShowSearchClearGlyph =>
        ShowSearchGlyph &&
        _input is TextBox searchBox &&
        !searchBox.ReadOnly &&
        searchBox.Enabled &&
        !string.IsNullOrEmpty(searchBox.Text);

    private Rectangle GetSearchClearButtonBounds()
    {
        if (!ShowSearchClearGlyph || Width <= 24 || Height <= 12)
        {
            return Rectangle.Empty;
        }
        var dpiScale = Math.Max(1F, DeviceDpi / 96F);
        var size = Math.Max(18, (int)Math.Round(20 * dpiScale));
        var rightInset = Math.Max(6, (int)Math.Round(7 * dpiScale));
        return new Rectangle(
            Math.Max(0, Width - size - rightInset),
            (Height - size) / 2,
            size,
            size);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!ShowSearchClearGlyph)
        {
            if (_clearHovered)
            {
                _clearHovered = false;
                Cursor = Cursors.Default;
                Invalidate();
            }
            return;
        }
        var overClear = GetSearchClearButtonBounds().Contains(e.Location);
        if (overClear != _clearHovered)
        {
            _clearHovered = overClear;
            Cursor = overClear ? Cursors.Hand : Cursors.IBeam;
            Invalidate();
        }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_clearHovered)
        {
            _clearHovered = false;
            Cursor = Cursors.Default;
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left &&
            ShowSearchClearGlyph &&
            GetSearchClearButtonBounds().Contains(e.Location) &&
            _input is TextBox searchBox)
        {
            _clearHovered = false;
            Cursor = Cursors.Default;
            searchBox.Clear();
            searchBox.Focus();
            return;
        }
        base.OnMouseDown(e);
    }

    public void ApplyPalette(ThemePalette palette)
    {
        FillColor = palette.InputBackColor;
        BorderColor = ThemeStyler.IsDark(palette)
            ? palette.BorderColor
            : UiDesign.Blend(palette.BorderColor, palette.MutedTextColor, 0.22F);
        FocusBorderColor = palette.FocusColor;
        GlyphColor = palette.MutedTextColor;
        _input.BackColor = FillColor;
        _input.ForeColor = palette.TextColor;
        if (_input is TextBox textBox)
        {
            textBox.BorderStyle = BorderStyle.None;
            if (!textBox.Multiline)
            {
                textBox.AutoSize = true;
            }
        }
        else if (_input is ComboBox comboBox)
        {
            comboBox.FlatStyle = FlatStyle.Flat;
        }

        if (_input is ThemedComboBox themedComboBox)
        {
            themedComboBox.ApplyPalette(palette);
        }
        PerformLayout();
        Invalidate();
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        LayoutInput();
    }

    private void LayoutInput()
    {
        if (_layingOutInput || ClientSize.Width <= 0 || ClientSize.Height <= 0)
        {
            return;
        }

        _layingOutInput = true;
        try
        {
            var left = Math.Max(2, Padding.Left);
            var clearReserve = ShowSearchClearGlyph
                ? Math.Max(22, (int)Math.Round(24 * Math.Max(1F, DeviceDpi / 96F)))
                : 0;
            var right = Math.Max(2, Padding.Right + clearReserve);
            var width = Math.Max(1, ClientSize.Width - left - right);
            var maximumHeight = Math.Max(1, ClientSize.Height - 4);
            var preferredHeight = _input switch
            {
                TextBox textBox when !textBox.Multiline => textBox.PreferredHeight,
                ComboBox comboBox => comboBox.PreferredHeight,
                _ => maximumHeight
            };
            var height = Math.Min(maximumHeight, Math.Max(1, preferredHeight));
            var top = Math.Max(2, (ClientSize.Height - height) / 2);
            _input.SetBounds(left, top, width, height);
            if (_input is TextBox inputTextBox)
            {
                ApplyTextBoxMargins(inputTextBox);
            }

            // Native single-line inputs can normalize their own height after SetBounds.
            // Recenter using the resulting height so high-DPI glyphs keep equal breathing room.
            var centeredTop = Math.Max(2, (ClientSize.Height - _input.Height) / 2);
            if (_input.Top != centeredTop)
            {
                _input.Top = centeredTop;
            }
        }
        finally
        {
            _layingOutInput = false;
        }
    }

    private void ApplyTextBoxMargins(TextBox textBox)
    {
        if (!textBox.IsHandleCreated)
        {
            return;
        }

        // Borderless native EDIT controls can place the first glyph at x=0. At
        // 200% DPI the left edge of a drive letter such as "C" is then clipped
        // into two dots and visually looks like a leading colon. Give every
        // shell-hosted text box a small DPI-aware internal breathing margin.
        var margin = Math.Max(10, (int)Math.Round(DeviceDpi / 12D));
        var packedMargins = (margin & 0xFFFF) | ((margin & 0xFFFF) << 16);
        SendMessage(
            textBox.Handle,
            EmSetMargins,
            (IntPtr)(EcLeftMargin | EcRightMargin),
            (IntPtr)packedMargins);
    }

    private void SetFocused(bool focused)
    {
        _focused = focused;
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (Width <= 1 || Height <= 1)
        {
            return;
        }

        UiDesign.PaintParentBackdrop(e.Graphics, this);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = UiDesign.CreateRoundedPath(
            new RectangleF(0.5F, 0.5F, Math.Max(1F, Width - 1F), Math.Max(1F, Height - 1F)),
            Radius);
        using var brush = new SolidBrush(FillColor);
        e.Graphics.FillPath(brush, path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 1 || Height <= 1)
        {
            return;
        }

        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var dpiScale = Math.Max(1F, DeviceDpi / 96F);
        var borderWidth = _focused
            ? Math.Max(1.6F, 1.35F * dpiScale)
            : Math.Max(1F, dpiScale);
        var inset = Math.Max(0.5F, borderWidth / 2F);
        var bounds = new RectangleF(
            inset,
            inset,
            Math.Max(1F, Width - (inset * 2F)),
            Math.Max(1F, Height - (inset * 2F)));
        using var path = UiDesign.CreateRoundedPath(bounds, Radius);
        using var pen = new Pen(_focused ? FocusBorderColor : BorderColor, borderWidth);
        e.Graphics.DrawPath(pen, path);

        if (ShowSearchGlyph)
        {
            using var glyphPen = new Pen(
                _focused ? FocusBorderColor : GlyphColor,
                Math.Max(1.6F, 1.45F * dpiScale))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            var circleDiameter = 11F * dpiScale;
            var glyphLeft = Math.Max(10F * dpiScale, (Padding.Left - (15F * dpiScale)) * 0.5F);
            var glyphTop = (Height - circleDiameter) * 0.5F - (1F * dpiScale);
            e.Graphics.DrawEllipse(glyphPen, glyphLeft, glyphTop, circleDiameter, circleDiameter);
            var handleStartX = glyphLeft + (circleDiameter * 0.82F);
            var handleStartY = glyphTop + (circleDiameter * 0.82F);
            e.Graphics.DrawLine(
                glyphPen,
                handleStartX,
                handleStartY,
                handleStartX + (4.2F * dpiScale),
                handleStartY + (4.2F * dpiScale));

            if (ShowSearchClearGlyph)
            {
                var clearRect = GetSearchClearButtonBounds();
                if (!clearRect.IsEmpty)
                {
                    using var pillBrush = new SolidBrush(Color.FromArgb(
                        _clearHovered ? 56 : 26,
                        _clearHovered ? FocusBorderColor : GlyphColor));
                    e.Graphics.FillEllipse(pillBrush, clearRect);
                    var crossHalf = Math.Max(3.0F, 3.3F * dpiScale);
                    var cx = clearRect.Left + (clearRect.Width / 2F);
                    var cy = clearRect.Top + (clearRect.Height / 2F);
                    using var crossPen = new Pen(
                        _clearHovered ? FocusBorderColor : GlyphColor,
                        Math.Max(1.5F, 1.35F * dpiScale))
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round
                    };
                    e.Graphics.DrawLine(crossPen, cx - crossHalf, cy - crossHalf, cx + crossHalf, cy + crossHalf);
                    e.Graphics.DrawLine(crossPen, cx - crossHalf, cy + crossHalf, cx + crossHalf, cy - crossHalf);
                }
            }
        }

        base.OnPaint(e);
    }

    private const uint EmSetMargins = 0x00D3;
    private const int EcLeftMargin = 0x0001;
    private const int EcRightMargin = 0x0002;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(
        IntPtr hWnd,
        uint message,
        IntPtr wParam,
        IntPtr lParam);
}

internal sealed class ThemedComboBox : ComboBox
{
    private const int WmPaint = 0x000F;
    private const int WmPrintClient = 0x0318;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color ItemBackColor { get; set; } = Color.White;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color ItemTextColor { get; set; } = Color.Black;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color SelectedItemBackColor { get; set; } = Color.RoyalBlue;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color SelectedItemTextColor { get; set; } = Color.White;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color ChevronColor { get; set; } = Color.DimGray;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FocusChevronColor { get; set; } = Color.RoyalBlue;

    public ThemedComboBox()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        IntegralHeight = false;
        FlatStyle = FlatStyle.Flat;
        UpdateItemMetrics();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        UpdateItemMetrics();
        Parent?.PerformLayout();
    }

    private void UpdateItemMetrics()
    {
        var itemHeight = Math.Max(28, Font.Height + 8);
        if (ItemHeight != itemHeight)
        {
            ItemHeight = itemHeight;
        }

        DropDownHeight = itemHeight * 7;
    }

    public void ApplyPalette(ThemePalette palette)
    {
        BackColor = palette.InputBackColor;
        ForeColor = palette.TextColor;
        ItemBackColor = palette.SurfaceColor;
        ItemTextColor = palette.TextColor;
        SelectedItemBackColor = UiDesign.Blend(palette.PrimaryColor, palette.SurfaceColor, 0.18F);
        SelectedItemTextColor = Color.White;
        ChevronColor = palette.MutedTextColor;
        FocusChevronColor = palette.FocusColor;
        Invalidate();
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0)
        {
            return;
        }

        var isComboBoxEdit = (e.State & DrawItemState.ComboBoxEdit) != 0;
        var selected = !isComboBoxEdit && (e.State & DrawItemState.Selected) != 0;
        var backgroundColor = isComboBoxEdit
            ? BackColor
            : selected ? SelectedItemBackColor : ItemBackColor;
        using var background = new SolidBrush(backgroundColor);
        e.Graphics.FillRectangle(background, e.Bounds);
        var textColor = isComboBoxEdit
            ? ForeColor
            : selected ? SelectedItemTextColor : ItemTextColor;
        var itemText = GetItemText(Items[e.Index]) ?? string.Empty;
        var horizontalInset = isComboBoxEdit && Parent is ModernInputShell ? -3 : -10;
        var textBounds = Rectangle.Inflate(e.Bounds, horizontalInset, 0);
        textBounds = UiDesign.CenterTextVertically(e.Graphics, itemText, Font, textBounds);
        TextRenderer.DrawText(
            e.Graphics,
            itemText,
            Font,
            textBounds,
            textColor,
            TextFormatFlags.SingleLine |
            TextFormatFlags.Left |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPadding |
            TextFormatFlags.NoPrefix);
        if (!isComboBoxEdit)
        {
            e.DrawFocusRectangle();
        }
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        if ((m.Msg == WmPaint || (m.Msg == WmPrintClient && m.WParam != IntPtr.Zero)) &&
            Parent is ModernInputShell &&
            DropDownStyle == ComboBoxStyle.DropDownList &&
            Width > 12 &&
            Height > 8 &&
            IsHandleCreated)
        {
            using var graphics = m.Msg == WmPrintClient
                ? Graphics.FromHdc(m.WParam)
                : Graphics.FromHwnd(Handle);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            var back = BackColor;
            using var maskPen = new Pen(back, 2F);
            graphics.DrawRectangle(maskPen, 0.5F, 0.5F, Width - 1F, Height - 1F);
            graphics.DrawRectangle(maskPen, 1.5F, 1.5F, Width - 3F, Height - 3F);

            var dpiScale = Math.Max(1F, DeviceDpi / 96F);
            var arrowAreaWidth = Math.Max(
                SystemInformation.VerticalScrollBarWidth + 4,
                (int)Math.Round(24 * dpiScale));
            var arrowRect = new Rectangle(Math.Max(0, Width - arrowAreaWidth), 0, arrowAreaWidth, Height);
            using var backBrush = new SolidBrush(back);
            graphics.FillRectangle(backBrush, arrowRect);

            var cx = arrowRect.Left + (arrowRect.Width / 2F);
            var cy = Height / 2F;
            var half = Math.Max(3.4F, 4.0F * dpiScale);
            using var chevronPen = new Pen(
                Focused || DroppedDown ? FocusChevronColor : ChevronColor,
                Math.Max(1.5F, 1.45F * dpiScale))
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };
            if (DroppedDown)
            {
                graphics.DrawLines(chevronPen,
                [
                    new PointF(cx - half, cy + (half * 0.42F)),
                    new PointF(cx, cy - (half * 0.58F)),
                    new PointF(cx + half, cy + (half * 0.42F))
                ]);
            }
            else
            {
                graphics.DrawLines(chevronPen,
                [
                    new PointF(cx - half, cy - (half * 0.42F)),
                    new PointF(cx, cy + (half * 0.58F)),
                    new PointF(cx + half, cy - (half * 0.42F))
                ]);
            }
        }
    }
}

internal sealed class ThemePicker : Control
{
    private readonly List<string> _items = [];
    private readonly ContextMenuStrip _menu = new()
    {
        AutoSize = false,
        ShowCheckMargin = false,
        ShowImageMargin = false,
        Padding = new Padding(6),
        Margin = Padding.Empty
    };
    private int _selectedIndex = -1;
    private bool _hovered;
    private bool _pressed;
    private bool _menuOpen;
    private long _skipClickUntil;
    private Color _fillColor = Color.White;
    private Color _hoverColor = Color.WhiteSmoke;
    private Color _pressedColor = Color.Gainsboro;
    private Color _borderColor = Color.LightGray;
    private Color _focusColor = Color.RoyalBlue;
    private Color _textColor = Color.Black;
    private Color _chevronColor = Color.DimGray;
    private Color _menuBackColor = Color.White;
    private Color _menuBackColorEnd = Color.WhiteSmoke;
    private Color _menuTextColor = Color.Black;
    private Color _menuSelectedColor = Color.AliceBlue;

    public ThemePicker()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.SupportsTransparentBackColor |
            ControlStyles.Selectable,
            true);
        TabStop = true;
        Cursor = Cursors.Hand;
        AccessibleRole = AccessibleRole.ComboBox;
        AccessibleName = "外观模式";
        Size = new Size(216, 46);
        Font = UiFontCache.Get("Microsoft YaHei UI", 9F);
        _menu.Opened += (_, _) =>
        {
            _menuOpen = true;
            Invalidate();
        };
        _menu.Closed += (_, args) =>
        {
            _menuOpen = false;
            _pressed = false;
            // When the popup closes because the user clicked the owner (which is
            // common when it opens upward at the bottom of the sidebar), WinForms
            // raises the owner's Click after Closed. Ignore only that immediate
            // follow-up click so the menu does not reopen by itself.
            _skipClickUntil = args.CloseReason is
                ToolStripDropDownCloseReason.AppFocusChange or
                ToolStripDropDownCloseReason.AppClicked or
                ToolStripDropDownCloseReason.CloseCalled
                ? Environment.TickCount64 + 350
                : 0;
            Invalidate();
        };
    }

    public event EventHandler? SelectedIndexChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int SelectedIndex
    {
        get => _selectedIndex;
        set
        {
            var normalized = _items.Count == 0 ? -1 : Math.Clamp(value, 0, _items.Count - 1);
            if (_selectedIndex == normalized)
            {
                return;
            }

            _selectedIndex = normalized;
            Text = normalized >= 0 ? _items[normalized] : "";
            SyncMenuItems();
            Invalidate();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void SetItems(IEnumerable<string> items)
    {
        _items.Clear();
        _items.AddRange(items.Where(value => !string.IsNullOrWhiteSpace(value)));
        RebuildMenu();
        if (_items.Count == 0)
        {
            _selectedIndex = -1;
            Text = "";
        }
        else if (_selectedIndex < 0 || _selectedIndex >= _items.Count)
        {
            _selectedIndex = 0;
            Text = _items[0];
        }
        SyncMenuItems();
        Invalidate();
    }

    public void ApplyPalette(ThemePalette palette)
    {
        _fillColor = palette.SidebarHoverColor;
        _hoverColor = UiDesign.Blend(palette.SidebarHoverColor, palette.SecondaryAccentColor, 0.12F);
        _pressedColor = UiDesign.Blend(palette.SidebarSelectedColor, palette.AccentColor, 0.12F);
        _borderColor = palette.SidebarBorderColor;
        _focusColor = palette.AccentColor;
        _textColor = palette.SidebarTextColor;
        _chevronColor = palette.SidebarMutedTextColor;
        // The picker lives in the sidebar, so its popup must read as part of the
        // selected theme instead of opening a detached white native menu.
        _menuBackColor = palette.SidebarColor;
        _menuBackColorEnd = UiDesign.Blend(palette.SidebarColor, palette.HeroEndColor, 0.22F);
        _menuTextColor = palette.SidebarTextColor;
        _menuSelectedColor = UiDesign.Blend(palette.SidebarSelectedColor, palette.AccentColor, 0.18F);
        ForeColor = _textColor;
        BackColor = Color.Transparent;
        ApplyMenuPalette();
        Invalidate();
    }

    protected override void OnFontChanged(EventArgs e)
    {
        base.OnFontChanged(e);
        RebuildMenu();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovered = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = false;
        _pressed = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left)
        {
            if (_menuOpen || _menu.Visible)
            {
                _menu.Close(ToolStripDropDownCloseReason.CloseCalled);
                _pressed = false;
                Invalidate();
                return;
            }

            _pressed = true;
            Focus();
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        _pressed = false;
        Invalidate();
    }

    protected override void OnClick(EventArgs e)
    {
        base.OnClick(e);
        if (_skipClickUntil > Environment.TickCount64)
        {
            _skipClickUntil = 0;
            return;
        }
        _skipClickUntil = 0;
        if (_menu.Visible)
        {
            // The popup can open upward when the picker is in the bottom sidebar.
            // Treat a second click on the picker as an explicit toggle so it never
            // appears stuck open behind the control.
            _menu.Close(ToolStripDropDownCloseReason.Keyboard);
            return;
        }
        ShowMenu();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode is Keys.Enter or Keys.Space or Keys.F4 ||
            (e.Alt && e.KeyCode == Keys.Down))
        {
            ShowMenu();
            e.Handled = true;
            e.SuppressKeyPress = true;
            return;
        }

        if (_items.Count == 0 || e.KeyCode is not (Keys.Up or Keys.Down))
        {
            return;
        }

        SelectedIndex = e.KeyCode == Keys.Up
            ? Math.Max(0, SelectedIndex - 1)
            : Math.Min(_items.Count - 1, SelectedIndex + 1);
        e.Handled = true;
        e.SuppressKeyPress = true;
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // AllPaintingInWmPaint + UserPaint: OnPaint paints the aligned parent backdrop slice.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 1 || Height <= 1)
        {
            return;
        }

        UiDesign.PaintParentBackdrop(e.Graphics, this);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = new RectangleF(0.75F, 0.75F, Math.Max(1F, Width - 1.5F), Math.Max(1F, Height - 1.5F));
        using var path = UiDesign.CreateRoundedPath(bounds, Math.Max(8, ScaleLogical(10)));
        var fill = _pressed || _menuOpen
            ? _pressedColor
            : _hovered
                ? _hoverColor
                : _fillColor;
        using (var brush = new SolidBrush(fill))
        {
            e.Graphics.FillPath(brush, path);
        }

        using (var pen = new Pen(Focused || _menuOpen ? _focusColor : _borderColor, Focused || _menuOpen ? 1.6F : 1F))
        {
            e.Graphics.DrawPath(pen, path);
        }

        var chevronAreaWidth = ScaleLogical(38);
        var textBounds = new Rectangle(
            ScaleLogical(14),
            2,
            Math.Max(1, Width - ScaleLogical(14) - chevronAreaWidth),
            Math.Max(1, Height - 4));
        textBounds = UiDesign.CenterTextVertically(e.Graphics, Text, Font, textBounds);
        TextRenderer.DrawText(
            e.Graphics,
            Text,
            Font,
            textBounds,
            Enabled ? _textColor : ControlPaint.Dark(_textColor),
            TextFormatFlags.SingleLine |
            TextFormatFlags.Left |
            TextFormatFlags.VerticalCenter |
            TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix |
            TextFormatFlags.NoPadding);

        var centerX = Width - (chevronAreaWidth / 2);
        var centerY = Height / 2;
        var half = Math.Max(3, ScaleLogical(4));
        using var chevronPen = new Pen(_menuOpen ? _focusColor : _chevronColor, Math.Max(1.5F, DeviceDpi / 96F * 1.45F))
        {
            StartCap = LineCap.Round,
            EndCap = LineCap.Round,
            LineJoin = LineJoin.Round
        };
        if (_menuOpen)
        {
            e.Graphics.DrawLines(chevronPen,
            [
                new Point(centerX - half, centerY + 2),
                new Point(centerX, centerY - half + 1),
                new Point(centerX + half, centerY + 2)
            ]);
        }
        else
        {
            e.Graphics.DrawLines(chevronPen,
            [
                new Point(centerX - half, centerY - 2),
                new Point(centerX, centerY + half - 1),
                new Point(centerX + half, centerY - 2)
            ]);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }

    private void ShowMenu()
    {
        if (_items.Count == 0)
        {
            return;
        }

        SyncMenuItems();
        var itemHeight = Math.Max(32, Font.Height + ScaleLogical(9));
        var preferredMenuWidth = Math.Max(Width, ScaleLogical(188));
        var preferredMenuHeight = (itemHeight * _menu.Items.Count) + _menu.Padding.Vertical + 2;
        var popupConstraintBounds = GetPopupConstraintBounds();
        var menuWidth = popupConstraintBounds.Width > 0
            ? Math.Min(preferredMenuWidth, popupConstraintBounds.Width)
            : preferredMenuWidth;
        var menuHeight = popupConstraintBounds.Height > 0
            ? Math.Min(preferredMenuHeight, popupConstraintBounds.Height)
            : preferredMenuHeight;
        foreach (ToolStripItem item in _menu.Items)
        {
            item.AutoSize = false;
            item.Size = new Size(menuWidth - _menu.Padding.Horizontal, itemHeight);
        }
        _menu.MaximumSize = new Size(menuWidth, menuHeight);
        _menu.Size = new Size(menuWidth, menuHeight);

        if (popupConstraintBounds.Width <= 0 || popupConstraintBounds.Height <= 0)
        {
            _menu.Show(this, new Point(0, Height), ToolStripDropDownDirection.BelowRight);
            return;
        }

        var anchorBounds = RectangleToScreen(ClientRectangle);
        var popupBounds = CalculateMenuBounds(popupConstraintBounds, anchorBounds, _menu.Size);
        _menu.Show(popupBounds.Location);
        if (_menu.Bounds != popupBounds)
        {
            // ContextMenuStrip is a top-level window and is not clipped by its owner.
            // Enforce the sidebar bounds again after the native handle applies DPI scaling.
            _menu.Bounds = popupBounds;
        }
    }

    private Rectangle GetPopupConstraintBounds()
    {
        Control? container = Parent;
        while (container != null &&
               !string.Equals(container.Name, "Sidebar", StringComparison.Ordinal))
        {
            container = container.Parent;
        }

        container ??= FindForm();
        if (container == null || container.ClientSize.Width <= 0 || container.ClientSize.Height <= 0)
        {
            return Rectangle.Empty;
        }

        var bounds = new Rectangle(container.PointToScreen(Point.Empty), container.ClientSize);
        var inset = Math.Min(ScaleLogical(6), Math.Max(0, Math.Min(bounds.Width, bounds.Height) / 4));
        if (bounds.Width > inset * 2 && bounds.Height > inset * 2)
        {
            bounds.Inflate(-inset, -inset);
        }
        return bounds;
    }

    private static Rectangle CalculateMenuBounds(
        Rectangle ownerClientBounds,
        Rectangle anchorBounds,
        Size menuSize)
    {
        var width = Math.Min(Math.Max(1, menuSize.Width), Math.Max(1, ownerClientBounds.Width));
        var height = Math.Min(Math.Max(1, menuSize.Height), Math.Max(1, ownerClientBounds.Height));
        var maxX = Math.Max(ownerClientBounds.Left, ownerClientBounds.Right - width);
        var x = Math.Clamp(anchorBounds.Left, ownerClientBounds.Left, maxX);

        var spaceBelow = Math.Max(0, ownerClientBounds.Bottom - anchorBounds.Bottom);
        var spaceAbove = Math.Max(0, anchorBounds.Top - ownerClientBounds.Top);
        var openAbove = spaceBelow < height && spaceAbove >= spaceBelow;
        var preferredY = openAbove
            ? anchorBounds.Top - height
            : anchorBounds.Bottom;
        var maxY = Math.Max(ownerClientBounds.Top, ownerClientBounds.Bottom - height);
        var y = Math.Clamp(preferredY, ownerClientBounds.Top, maxY);
        return new Rectangle(x, y, width, height);
    }

    private void RebuildMenu()
    {
        var previousItems = _menu.Items.Cast<ToolStripItem>().ToArray();
        _menu.Items.Clear();
        foreach (var previousItem in previousItems)
        {
            previousItem.Dispose();
        }
        for (var index = 0; index < _items.Count; index++)
        {
            var itemIndex = index;
            var item = new ToolStripMenuItem
            {
                AutoSize = false,
                Font = Font,
                Padding = new Padding(ScaleLogical(8), 0, ScaleLogical(8), 0),
                Tag = itemIndex
            };
            item.Click += (_, _) => SelectedIndex = itemIndex;
            _menu.Items.Add(item);
        }
        ApplyMenuPalette();
        SyncMenuItems();
    }

    private void SyncMenuItems()
    {
        for (var index = 0; index < _menu.Items.Count; index++)
        {
            var selected = index == _selectedIndex;
            _menu.Items[index].Text = (selected ? "✓  " : "    ") + _items[index];
            _menu.Items[index].AccessibleName = _items[index] + (selected ? "，当前" : "");
        }
    }

    private void ApplyMenuPalette()
    {
        _menu.BackColor = _menuBackColor;
        _menu.ForeColor = _menuTextColor;
        _menu.Renderer = new ThemePickerMenuRenderer(
            _menuBackColor,
            _menuBackColorEnd,
            _menuTextColor,
            _menuSelectedColor,
            _borderColor,
            _focusColor);
        foreach (ToolStripItem item in _menu.Items)
        {
            item.BackColor = _menuBackColor;
            item.ForeColor = _menuTextColor;
        }
    }

    private int ScaleLogical(int value) => Math.Max(1, (int)Math.Round(value * DeviceDpi / 96D));
}

internal sealed class ThemePickerMenuRenderer(
    Color backColor,
    Color backColorEnd,
    Color textColor,
    Color selectedColor,
    Color borderColor,
    Color accentColor) : ToolStripRenderer
{
    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        if (e.AffectedBounds.Width <= 0 || e.AffectedBounds.Height <= 0)
        {
            return;
        }

        using var brush = new LinearGradientBrush(
            e.AffectedBounds,
            backColor,
            backColorEnd,
            LinearGradientMode.Horizontal);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var pen = new Pen(borderColor, 1F);
        var bounds = new Rectangle(0, 0, Math.Max(1, e.ToolStrip.Width - 1), Math.Max(1, e.ToolStrip.Height - 1));
        e.Graphics.DrawRectangle(pen, bounds);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = new RectangleF(2.5F, 1.5F, Math.Max(1, e.Item.Width - 5F), Math.Max(1, e.Item.Height - 3F));
        var color = e.Item.Selected ? selectedColor : Color.FromArgb(0, backColor);
        using var path = UiDesign.CreateRoundedPath(bounds, 8F);
        using var brush = new SolidBrush(color);
        e.Graphics.FillPath(brush, path);
        if (e.Item.Selected)
        {
            using var pen = new Pen(Color.FromArgb(110, accentColor), 1F);
            e.Graphics.DrawPath(pen, path);
        }
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = textColor;
        e.TextFormat = TextFormatFlags.SingleLine |
                       TextFormatFlags.Left |
                       TextFormatFlags.VerticalCenter |
                       TextFormatFlags.NoPrefix |
                       TextFormatFlags.EndEllipsis;
        base.OnRenderItemText(e);
    }
}

internal sealed class PillLabel : Label
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillColor { get; set; } = Color.Transparent;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color StrokeColor { get; set; } = Color.Transparent;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color DotColor { get; set; } = Color.Transparent;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool ShowDot { get; set; }

    public PillLabel()
    {
        AutoSize = false;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.SupportsTransparentBackColor,
            true);
        BackColor = Color.Transparent;
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // AllPaintingInWmPaint + UserPaint: OnPaint paints the aligned parent backdrop slice.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 1 || Height <= 1)
        {
            return;
        }

        UiDesign.PaintParentBackdrop(e.Graphics, this);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var bounds = new RectangleF(0.5F, 0.5F, Math.Max(1F, Width - 1F), Math.Max(1F, Height - 1F));
        using var path = UiDesign.CreateRoundedPath(bounds, Height / 2F);
        using (var brush = new SolidBrush(FillColor))
        {
            e.Graphics.FillPath(brush, path);
        }

        if (StrokeColor.A > 0)
        {
            using var pen = new Pen(StrokeColor, 1F);
            e.Graphics.DrawPath(pen, path);
        }

        var textRect = Rectangle.Inflate(ClientRectangle, -10, -2);
        if (ShowDot)
        {
            var dotSize = Math.Max(5, Math.Min(8, Height / 4));
            var dotY = (Height - dotSize) / 2;
            using var dotBrush = new SolidBrush(DotColor);
            e.Graphics.FillEllipse(dotBrush, textRect.Left, dotY, dotSize, dotSize);
            textRect.X += dotSize + 7;
            textRect.Width = Math.Max(1, textRect.Width - dotSize - 7);
        }

        var flags = TextFormatFlags.SingleLine |
                    TextFormatFlags.VerticalCenter |
                    TextFormatFlags.EndEllipsis |
                    TextFormatFlags.NoPadding |
                    TextFormatFlags.NoPrefix;
        flags |= TextAlign switch
        {
            ContentAlignment.MiddleLeft or ContentAlignment.TopLeft or ContentAlignment.BottomLeft => TextFormatFlags.Left,
            ContentAlignment.MiddleRight or ContentAlignment.TopRight or ContentAlignment.BottomRight => TextFormatFlags.Right,
            _ => TextFormatFlags.HorizontalCenter
        };
        var textFont = Font;
        var measured = TextRenderer.MeasureText(
            e.Graphics,
            Text,
            Font,
            new Size(int.MaxValue, Math.Max(1, textRect.Height)),
            TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        if (measured.Width > textRect.Width && textRect.Width > 0)
        {
            var size = Math.Max(7F, Font.Size * textRect.Width / measured.Width * 0.94F);
            if (size < Font.Size - 0.05F)
            {
                textFont = UiFontCache.Get(Font.FontFamily, size, Font.Style, GraphicsUnit.Point);
            }
        }

        var textBounds = UiDesign.CenterTextVertically(e.Graphics, Text, textFont, textRect);
        TextRenderer.DrawText(e.Graphics, Text, textFont, textBounds, ForeColor, flags);
    }
}

internal sealed class QuotaProgressBar : Control
{
    private double _value;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public double Value
    {
        get => _value;
        set
        {
            _value = Math.Clamp(value, 0D, 100D);
            Invalidate();
        }
    }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color TrackColor { get; set; } = Color.LightGray;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color FillColor { get; set; } = Color.RoyalBlue;

    public QuotaProgressBar()
    {
        Height = 5;
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint |
            ControlStyles.SupportsTransparentBackColor,
            true);
        BackColor = Color.Transparent;
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // AllPaintingInWmPaint + UserPaint: OnPaint paints the aligned parent backdrop slice.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 1 || Height <= 1)
        {
            return;
        }

        UiDesign.PaintParentBackdrop(e.Graphics, this);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new RectangleF(0F, 0F, Width, Height);
        using var trackPath = UiDesign.CreateRoundedPath(track, Height / 2F);
        using var trackBrush = new SolidBrush(TrackColor);
        e.Graphics.FillPath(trackBrush, trackPath);

        var fillWidth = (float)(Width * (_value / 100D));
        if (fillWidth < 1F)
        {
            return;
        }

        var clampedFillWidth = Math.Min(Width, Math.Max(Height, fillWidth));
        if (clampedFillWidth <= 0F)
        {
            return;
        }

        var fill = new RectangleF(0F, 0F, clampedFillWidth, Height);
        using var fillPath = UiDesign.CreateRoundedPath(fill, Height / 2F);
        using var fillBrush = new LinearGradientBrush(fill, FillColor, UiDesign.Blend(FillColor, Color.White, 0.18F), 0F);
        e.Graphics.FillPath(fillBrush, fillPath);
    }
}

internal static class GraphicsExtensions
{
    public static void FillRoundedRectangle(this Graphics graphics, Brush brush, RectangleF bounds, float radius)
    {
        using var path = UiDesign.CreateRoundedPath(bounds, radius);
        graphics.FillPath(brush, path);
    }
}

internal sealed class BufferedFlowLayoutPanel : FlowLayoutPanel, IBackdropPassthrough
{
    private const int ScrollFrameIntervalMilliseconds = 16;
    private const int ScrollSettleDelayMilliseconds = 85;
    private const float LogicalWheelStepPixels = 92F;
    private readonly System.Windows.Forms.Timer _scrollFrameTimer;
    private readonly System.Windows.Forms.Timer _scrollSettleTimer;
    private bool _scrollFramePending;
    private bool _scrollInProgress;
    private int _scrollRefreshVersion;
    private float _wheelPixelRemainder;

    public event EventHandler? ViewportChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UseBackdropSurface { get; set; }

    internal bool IsScrollInProgress => _scrollInProgress;

    public BufferedFlowLayoutPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        UpdateStyles();
        _scrollFrameTimer = new System.Windows.Forms.Timer
        {
            Interval = ScrollFrameIntervalMilliseconds
        };
        _scrollFrameTimer.Tick += HandleScrollFrame;
        _scrollSettleTimer = new System.Windows.Forms.Timer
        {
            Interval = ScrollSettleDelayMilliseconds
        };
        _scrollSettleTimer.Tick += HandleScrollSettled;
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (UseBackdropSurface && UiDesign.TryPaintBackdrop(e.Graphics, this, e.ClipRectangle))
        {
            return;
        }

        base.OnPaintBackground(e);
    }

    protected override void OnScroll(ScrollEventArgs se)
    {
        base.OnScroll(se);
        QueueScrollRefresh();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (e.Delta != 0 && ScrollByMouseWheelDelta(e.Delta))
        {
            if (e is HandledMouseEventArgs handled)
            {
                handled.Handled = true;
            }
            return;
        }

        // ScrollableControl's wheel path can call SetDisplayRectLocation/ScrollWindowEx
        // without raising OnScroll. Compare the native display position around the base
        // call so wheel and precision-touchpad scrolling receive the same repaint policy.
        var before = AutoScrollPosition;
        var refreshVersion = _scrollRefreshVersion;
        base.OnMouseWheel(e);
        if (AutoScrollPosition != before && refreshVersion == _scrollRefreshVersion)
        {
            QueueScrollRefresh();
        }
    }

    internal bool ScrollByMouseWheelDelta(int wheelDelta)
    {
        if (!AutoScroll || IsDisposed || Disposing || !IsHandleCreated || wheelDelta == 0)
        {
            return false;
        }

        var maxScrollY = Math.Max(0, DisplayRectangle.Height - ClientSize.Height);
        if (maxScrollY <= 0)
        {
            _wheelPixelRemainder = 0F;
            return false;
        }

        var dpiScale = Math.Max(1F, DeviceDpi / 96F);
        var wheelUnit = Math.Max(1, SystemInformation.MouseWheelScrollDelta);
        var stepPixels = LogicalWheelStepPixels * dpiScale;
        var deltaPixels = -(wheelDelta / (float)wheelUnit) * stepPixels;

        // Reset sub-pixel remainder on direction change so reversal feels immediate.
        if ((_wheelPixelRemainder > 0F && deltaPixels < 0F) ||
            (_wheelPixelRemainder < 0F && deltaPixels > 0F))
        {
            _wheelPixelRemainder = 0F;
        }

        var totalPixels = deltaPixels + _wheelPixelRemainder;
        var wholePixels = (int)MathF.Truncate(totalPixels);
        _wheelPixelRemainder = totalPixels - wholePixels;
        if (wholePixels == 0)
        {
            return true;
        }

        var currentY = Math.Max(0, -AutoScrollPosition.Y);
        var targetY = Math.Clamp(currentY + wholePixels, 0, maxScrollY);
        if (targetY == currentY)
        {
            _wheelPixelRemainder = 0F;
            return true;
        }

        var currentX = Math.Max(0, -AutoScrollPosition.X);
        AutoScrollPosition = new Point(currentX, targetY);
        QueueScrollRefresh();
        return true;
    }

    private void QueueScrollRefresh()
    {
        unchecked
        {
            _scrollRefreshVersion++;
        }
        _scrollInProgress = true;
        _scrollFramePending = true;
        if (!_scrollFrameTimer.Enabled)
        {
            ProcessScrollFrame();
            _scrollFrameTimer.Start();
        }
        _scrollSettleTimer.Stop();
        _scrollSettleTimer.Start();
    }

    private void HandleScrollFrame(object? sender, EventArgs e)
    {
        if (!_scrollFramePending)
        {
            _scrollFrameTimer.Stop();
            return;
        }
        ProcessScrollFrame();
    }

    private void ProcessScrollFrame()
    {
        _scrollFramePending = false;
        if (IsDisposed || Disposing || !IsHandleCreated)
        {
            return;
        }

        ViewportChanged?.Invoke(this, EventArgs.Empty);
        // Coalesce visible-viewport invalidations into Windows' natural WM_PAINT pass
        // instead of forcing synchronous multi-hundred-HWND Update() calls per wheel notch.
        InvalidateVisibleViewport(flush: false);
    }

    private void HandleScrollSettled(object? sender, EventArgs e)
    {
        _scrollSettleTimer.Stop();
        _scrollFrameTimer.Stop();
        _scrollFramePending = false;
        _scrollInProgress = false;
        _wheelPixelRemainder = 0F;
        if (IsDisposed || Disposing || !IsHandleCreated)
        {
            return;
        }

        ViewportChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisibleViewport(flush: false);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _scrollFrameTimer.Stop();
            _scrollSettleTimer.Stop();
            _scrollInProgress = false;
            _scrollFrameTimer.Tick -= HandleScrollFrame;
            _scrollSettleTimer.Tick -= HandleScrollSettled;
            _scrollFrameTimer.Dispose();
            _scrollSettleTimer.Dispose();
        }
        base.Dispose(disposing);
    }

    /// <summary>
    /// Invalidates just the currently visible portions of card children.  This is deliberately
    /// not Refresh(): native scrolling remains responsive and Windows can coalesce this with
    /// its own exposed-strip repaint.
    /// </summary>
    internal void InvalidateVisibleViewport(bool flush = false)
    {
        if (IsDisposed || Disposing || !IsHandleCreated)
        {
            return;
        }

        // Repaint only the currently exposed slice of every descendant. Invalidating only the
        // top-level card does not invalidate separately-windowed owner-drawn grandchildren;
        // after ScrollWindowEx copies the viewport those stale pixels appear as repeated rows
        // and planet bands. Screen-space clipping keeps off-screen chart/table work untouched.
        var viewportScreen = RectangleToScreen(ClientRectangle);
        var visibleSlices = new List<(Control Control, Rectangle Clip)>();
        Invalidate(ClientRectangle, invalidateChildren: false);
        CollectVisibleDescendantSlices(this, viewportScreen, visibleSlices);
        foreach (var (control, clip) in visibleSlices)
        {
            control.Invalidate(clip, invalidateChildren: false);
        }

        if (flush)
        {
            // Parents are collected before their children, preserving background/foreground
            // paint order while closing the native exposed-strip gap immediately.
            Update();
            foreach (var (control, _) in visibleSlices)
            {
                control.Update();
            }
        }
    }

    private static void CollectVisibleDescendantSlices(
        Control parent,
        Rectangle viewportScreen,
        ICollection<(Control Control, Rectangle Clip)> destination)
    {
        foreach (Control child in parent.Controls)
        {
            if (child.IsDisposed || !child.Visible || !child.IsHandleCreated)
            {
                continue;
            }

            var visibleScreen = Rectangle.Intersect(
                viewportScreen,
                child.RectangleToScreen(child.ClientRectangle));
            if (visibleScreen.Width <= 0 || visibleScreen.Height <= 0)
            {
                continue;
            }

            destination.Add((child, child.RectangleToClient(visibleScreen)));
            if (child.HasChildren)
            {
                CollectVisibleDescendantSlices(child, viewportScreen, destination);
            }
        }
    }

    internal static void ValidateNestedViewportRedraw()
    {
        using var panel = new BufferedFlowLayoutPanel
        {
            Size = new Size(320, 220),
            AutoScroll = true,
            WrapContents = false,
            FlowDirection = FlowDirection.TopDown
        };
        using var card = new Panel { Size = new Size(280, 620), Margin = Padding.Empty };
        using var visibleGrandchild = new Panel { Bounds = new Rectangle(12, 24, 240, 120) };
        using var hiddenGrandchild = new Panel { Bounds = new Rectangle(12, 430, 240, 120) };
        card.Controls.Add(visibleGrandchild);
        card.Controls.Add(hiddenGrandchild);
        panel.Controls.Add(card);
        panel.CreateControl();
        card.CreateControl();
        visibleGrandchild.CreateControl();
        hiddenGrandchild.CreateControl();
        panel.PerformLayout();

        var visibleInvalidations = 0;
        var hiddenInvalidations = 0;
        visibleGrandchild.Invalidated += (_, _) => visibleInvalidations++;
        hiddenGrandchild.Invalidated += (_, _) => hiddenInvalidations++;
        panel.InvalidateVisibleViewport(flush: false);
        if (visibleInvalidations == 0 || hiddenInvalidations != 0)
        {
            throw new InvalidOperationException(
                "Scrollable viewport redraw must directly invalidate visible nested controls only.");
        }

        visibleInvalidations = 0;
        var beforeWheel = panel.AutoScrollPosition;
        panel.OnMouseWheel(new MouseEventArgs(
            MouseButtons.None,
            0,
            0,
            0,
            -SystemInformation.MouseWheelScrollDelta));
        if (panel.AutoScrollPosition == beforeWheel ||
            !panel.IsScrollInProgress ||
            visibleInvalidations == 0)
        {
            throw new InvalidOperationException(
                "Mouse-wheel scrolling must enter the throttled nested-control redraw path.");
        }
    }
}

internal sealed class BufferedTableLayoutPanel : TableLayoutPanel, IBackdropPassthrough
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UseBackdropSurface { get; set; }

    public BufferedTableLayoutPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
        UpdateStyles();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (UseBackdropSurface && UiDesign.TryPaintBackdrop(e.Graphics, this, e.ClipRectangle))
        {
            return;
        }

        base.OnPaintBackground(e);
    }
}

internal static class ControlViewport
{
    /// <summary>
    /// WinForms keeps a child control Visible even after an AutoScroll parent moves it far
    /// outside the viewport.  Animated children must use screen-space intersection instead
    /// of Visible alone so off-screen timers cannot consume the UI thread while a list moves.
    /// </summary>
    public static bool IsInsideScrollableViewport(Control control)
    {
        if (control.IsDisposed || control.Disposing || !control.IsHandleCreated || !control.Visible)
        {
            return false;
        }

        var controlBounds = control.RectangleToScreen(control.ClientRectangle);
        if (controlBounds.Width <= 0 || controlBounds.Height <= 0)
        {
            return false;
        }

        for (Control? parent = control.Parent; parent != null; parent = parent.Parent)
        {
            if (parent.IsDisposed || parent.Disposing || !parent.Visible)
            {
                return false;
            }

            if (parent is not ScrollableControl { AutoScroll: true })
            {
                continue;
            }

            var viewport = parent.RectangleToScreen(parent.ClientRectangle);
            if (!controlBounds.IntersectsWith(viewport))
            {
                return false;
            }
        }

        return true;
    }

    public static bool HasActiveScrollAncestor(Control control)
    {
        for (Control? parent = control.Parent; parent != null; parent = parent.Parent)
        {
            if (parent is BufferedFlowLayoutPanel { IsScrollInProgress: true })
            {
                return true;
            }
        }
        return false;
    }
}

internal static class NativeWindowTheme
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int WmSetRedraw = 0x000B;
    private const uint RdwInvalidate = 0x0001;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr windowHandle,
        int attribute,
        ref int attributeValue,
        int attributeSize);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SetWindowTheme(
        IntPtr windowHandle,
        string subAppName,
        string? subIdList);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(
        IntPtr windowHandle,
        int message,
        IntPtr wParam,
        IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(
        IntPtr windowHandle,
        IntPtr updateRectangle,
        IntPtr updateRegion,
        uint flags);

    public static IDisposable SuspendRedraw(Control control)
    {
        var isTopLevelWindow = control is Form || ReferenceEquals(control.TopLevelControl, control);
        if (!ShouldSuspendRedraw(isTopLevelWindow) ||
            !OperatingSystem.IsWindows() ||
            control.IsDisposed ||
            !control.IsHandleCreated)
        {
            return RedrawScope.Empty;
        }

        return new RedrawScope(control);
    }

    private static bool ShouldSuspendRedraw(bool isTopLevelWindow) => !isTopLevelWindow;

    internal static void ValidateRedrawPolicy()
    {
        if (ShouldSuspendRedraw(isTopLevelWindow: true) ||
            !ShouldSuspendRedraw(isTopLevelWindow: false))
        {
            throw new InvalidOperationException(
                "WM_SETREDRAW must never be sent to the top-level application window.");
        }
    }

    public static void Apply(Form form, bool dark)
    {
        if (!OperatingSystem.IsWindows() || !form.IsHandleCreated)
        {
            return;
        }

        try
        {
            var enabled = dark ? 1 : 0;
            var size = Marshal.SizeOf<int>();
            if (DwmSetWindowAttribute(form.Handle, DwmwaUseImmersiveDarkMode, ref enabled, size) != 0)
            {
                DwmSetWindowAttribute(form.Handle, DwmwaUseImmersiveDarkModeBefore20H1, ref enabled, size);
            }
        }
        catch
        {
            // Title-bar theming is cosmetic and must never block account management.
        }
    }

    public static void ApplyScrollable(Control control, bool dark)
    {
        if (!OperatingSystem.IsWindows() || !control.IsHandleCreated)
        {
            return;
        }

        try
        {
            var themeName = dark ? "DarkMode_Explorer" : "Explorer";
            _ = SetWindowTheme(control.Handle, themeName, null);
            if (control is DataGridView)
            {
                foreach (Control child in control.Controls)
                {
                    if (child is ScrollBar && child.IsHandleCreated)
                    {
                        _ = SetWindowTheme(child.Handle, themeName, null);
                    }
                }
            }
        }
        catch
        {
            // Native scrollbar styling is cosmetic and varies between Windows builds.
        }
    }

    private sealed class RedrawScope : IDisposable
    {
        public static readonly IDisposable Empty = new RedrawScope();

        private Control? _control;
        private readonly IntPtr _windowHandle;

        private RedrawScope()
        {
        }

        public RedrawScope(Control control)
        {
            _control = control;
            _windowHandle = control.Handle;
            _ = SendMessage(_windowHandle, WmSetRedraw, IntPtr.Zero, IntPtr.Zero);
        }

        public void Dispose()
        {
            var control = Interlocked.Exchange(ref _control, null);
            if (control == null || control.IsDisposed || !control.IsHandleCreated)
            {
                return;
            }

            _ = SendMessage(_windowHandle, WmSetRedraw, new IntPtr(1), IntPtr.Zero);
            _ = RedrawWindow(
                _windowHandle,
                IntPtr.Zero,
                IntPtr.Zero,
                RdwInvalidate | RdwAllChildren | RdwUpdateNow);
        }
    }
}
