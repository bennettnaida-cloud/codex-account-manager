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
    SystemConfig,
    ProxyManagement,
    Plus,
    Refresh,
    Play,
    Phone,
    Terminal,
    Fold,
    Unfold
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

    [ThreadStatic]
    internal static Color? CaptureSolidBackdropColor;

    public static bool TryPaintBackdrop(Graphics graphics, Control control, Rectangle targetClip) =>
        TryPaintBackdropFromAncestor(graphics, control, control.Parent, targetClip);

    private static bool TryPaintBackdropFromAncestor(
        Graphics graphics,
        Control target,
        Control? startAncestor,
        Rectangle targetClip)
    {
        if (CaptureSolidBackdropColor is Color solidOverride)
        {
            var clip = targetClip.Width > 0 && targetClip.Height > 0 ? targetClip : target.ClientRectangle;
            using var overrideBrush = new SolidBrush(Color.FromArgb(255, solidOverride));
            graphics.FillRectangle(overrideBrush, clip);
            return true;
        }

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

            if (parent is RoundedPanel { SurfaceOpacity: < byte.MaxValue })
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
            var effectiveAlpha = opacity < 255 ? opacity : fillBack.A;
            var outerRounded = parentPanel.Parent as RoundedPanel;

            if (effectiveAlpha < 255)
            {
                var startFrom = outerRounded != null && outerRounded.SurfaceOpacity < 255
                    ? outerRounded.Parent
                    : parentPanel.Parent;
                if (!TryPaintBackdropFromAncestor(graphics, control, startFrom, clip))
                {
                    var fallback = ResolveParentBackColor(outerRounded ?? parentPanel);
                    using var fallbackBrush = new SolidBrush(Color.FromArgb(255, fallback));
                    graphics.FillRectangle(fallbackBrush, clip);
                }

                if (outerRounded != null &&
                    outerRounded.SurfaceOpacity < 255 &&
                    outerRounded.Width > 1 &&
                    outerRounded.Height > 1)
                {
                    PaintRoundedPanelTintSlice(
                        graphics,
                        outerRounded,
                        clip,
                        offsetX: control.Left + parentPanel.Left,
                        offsetY: control.Top + parentPanel.Top);
                }
            }

            if (effectiveAlpha > 0)
            {
                PaintRoundedPanelTintSlice(
                    graphics,
                    parentPanel,
                    clip,
                    offsetX: control.Left,
                    offsetY: control.Top);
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

    private static void PaintRoundedPanelTintSlice(
        Graphics graphics,
        RoundedPanel panel,
        Rectangle clip,
        int offsetX,
        int offsetY)
    {
        var opacity = panel.SurfaceOpacity;
        var fillBack = panel.EffectiveBackColor;
        var fillGradient = panel.EffectiveGradientColor;
        var effectiveAlpha = opacity < 255 ? opacity : fillBack.A;
        if (effectiveAlpha <= 0)
        {
            return;
        }

        var useGradient = panel.UseGradient &&
                          (!panel.ShowStarfield || panel.HeaderAmbientSkyOnly) &&
                          fillGradient.A > 0 &&
                          panel.Width > 2 &&
                          panel.Height > 2;
        var prevSmoothing = graphics.SmoothingMode;
        var prevPixelOffset = graphics.PixelOffsetMode;
        graphics.SmoothingMode = SmoothingMode.None;
        graphics.PixelOffsetMode = PixelOffsetMode.Half;
        try
        {
            var startColor = Color.FromArgb(effectiveAlpha, fillBack.R, fillBack.G, fillBack.B);
            if (useGradient)
            {
                var endAlpha = opacity < 255 ? opacity : fillGradient.A;
                var endColor = Color.FromArgb(endAlpha, fillGradient.R, fillGradient.G, fillGradient.B);
                var inset = panel.Radius > 0 ? 0.75F : 0F;
                var gradientBounds = new RectangleF(
                    inset - offsetX,
                    inset - offsetY,
                    Math.Max(1F, panel.Width - (inset * 2F)),
                    Math.Max(1F, panel.Height - (inset * 2F)));
                using var gradient = new LinearGradientBrush(
                    gradientBounds,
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
    private Bitmap? _chromeSpriteCache;
    private int _chromeSpriteKey;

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
    internal bool CenterGlyphWithText { get; set; }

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

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _chromeSpriteCache?.Dispose();
            _chromeSpriteCache = null;
        }
        base.Dispose(disposing);
    }

    private Bitmap EnsureButtonChromeSprite(Color fill, RectangleF bounds)
    {
        var key = HashCode.Combine(
            HashCode.Combine(Width, Height, Radius, Enabled, _hovered, _pressed, UseSurfaceSheen, ShowAccent),
            HashCode.Combine(fill.ToArgb(), GradientBackColor.ToArgb(), BorderColor.ToArgb(), FocusColor.ToArgb(), ShadowColor.ToArgb(), AccentColor.ToArgb()));
        if (_chromeSpriteCache != null &&
            _chromeSpriteKey == key &&
            _chromeSpriteCache.Width == Width &&
            _chromeSpriteCache.Height == Height)
        {
            return _chromeSpriteCache;
        }

        _chromeSpriteCache?.Dispose();
        var sprite = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(sprite))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            using var path = UiDesign.CreateRoundedPath(bounds, Radius);
            if (Enabled && ShadowColor.A > 0)
            {
                var shadowBounds = bounds;
                shadowBounds.Offset(0F, 1.4F);
                shadowBounds.Height = Math.Max(1F, shadowBounds.Height - 1.4F);
                using var shadowPath = UiDesign.CreateRoundedPath(shadowBounds, Radius);
                using var shadowBrush = new SolidBrush(ShadowColor);
                g.FillPath(shadowBrush, shadowPath);
            }

            var topFill = Enabled && UseSurfaceSheen
                ? UiDesign.Blend(fill, Color.White, fill.GetBrightness() < 0.45F ? 0.075F : 0.035F)
                : fill;
            using (var brush = new LinearGradientBrush(bounds, topFill, fill, 90F))
            {
                g.FillPath(brush, path);
            }

            if (Enabled && GradientBackColor.A > 0)
            {
                var overlayAlpha = Math.Clamp(GradientBackColor.A + (_hovered ? 22 : 0) - (_pressed ? 10 : 0), 0, 255);
                var overlayStart = Color.FromArgb(0, GradientBackColor.R, GradientBackColor.G, GradientBackColor.B);
                var overlayEnd = Color.FromArgb(overlayAlpha, GradientBackColor.R, GradientBackColor.G, GradientBackColor.B);
                using var overlay = new LinearGradientBrush(bounds, overlayStart, overlayEnd, 0F);
                g.FillPath(overlay, path);
            }

            if (Enabled && UseSurfaceSheen)
            {
                var highlightBounds = RectangleF.Inflate(bounds, -1.25F, -1.25F);
                highlightBounds.Height = Math.Max(1F, highlightBounds.Height - 1F);
                using var highlightPath = UiDesign.CreateRoundedPath(highlightBounds, Math.Max(2, Radius - 1));
                using var highlightPen = new Pen(Color.FromArgb(fill.GetBrightness() < 0.45F ? 34 : 54, Color.White), 1F);
                g.DrawPath(highlightPen, highlightPath);
            }

            if (BorderColor.A > 0)
            {
                var effectiveBorder = Enabled && _hovered && FocusColor.A > 0
                    ? UiDesign.Blend(BorderColor, FocusColor, 0.34F)
                    : BorderColor;
                using var borderPen = new Pen(effectiveBorder, 1F);
                g.DrawPath(borderPen, path);
            }

            if (ShowAccent && AccentColor.A > 0)
            {
                using var accentBrush = new SolidBrush(AccentColor);
                g.FillRoundedRectangle(accentBrush, new RectangleF(4F, 10F, 3F, Math.Max(8F, Height - 20F)), 1.5F);
            }
        }

        _chromeSpriteCache = sprite;
        _chromeSpriteKey = key;
        return sprite;
    }

    protected override void OnPaint(PaintEventArgs pevent)
    {
        if (Width <= 1 || Height <= 1)
        {
            return;
        }

        var graphics = pevent.Graphics;
        UiDesign.PaintParentBackdrop(graphics, this, pevent.ClipRectangle);

        var fill = !Enabled
            ? DisabledBackColor
            : _pressed
                ? PressedBackColor
                : _hovered
                    ? HoverBackColor
                    : BaseBackColor;
        var textColor = Enabled ? TextColor : DisabledTextColor;
        var bounds = new RectangleF(0.75F, 0.75F, Math.Max(1F, Width - 1.5F), Math.Max(1F, Height - 1.5F));
        var sprite = EnsureButtonChromeSprite(fill, bounds);
        graphics.SmoothingMode = SmoothingMode.None;
        graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        graphics.PixelOffsetMode = PixelOffsetMode.None;
        graphics.DrawImage(sprite, new Rectangle(0, 0, Width, Height), 0, 0, Width, Height, GraphicsUnit.Pixel);
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;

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
            int gap = CenterGlyphWithText ? (int)Math.Round(5 * DeviceDpi / 96F) : 8;
            if (CenterGlyphWithText)
            {
                var natural = TextRenderer.MeasureText(graphics, Text, Font, Size.Empty,
                    TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine).Width;
                var inset = Math.Max(0, (content.Width - natural - IconWidth - gap) / 2);
                content.X += inset;
                content.Width -= inset;
            }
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

            content.X += IconWidth + gap;
            content.Width = Math.Max(1, content.Width - IconWidth - gap);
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
        if (CenterGlyphWithText) size = Math.Min(IconWidth, 14 * scale);
        else if (!ShowIconTile && Name.StartsWith("SidebarNav", StringComparison.Ordinal))
            size = Math.Min(IconWidth, 18 * scale);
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
            case ModernButtonGlyph.Play:
                graphics.DrawPolygon(pen, new PointF[] {
                    new(cx-r*.56F, cy-r*.78F), new(cx+r*.77F, cy), new(cx-r*.56F, cy+r*.78F) });
                break;
            case ModernButtonGlyph.Phone:
                using (var phone = UiDesign.CreateRoundedPath(new RectangleF(cx-r*.59F,cy-r*.92F,r*1.18F,r*1.84F), scale*1.5F))
                    graphics.DrawPath(pen, phone);
                graphics.DrawLine(pen, cx-r*.12F, cy+r*.53F, cx+r*.12F, cy+r*.53F);
                break;
            case ModernButtonGlyph.Terminal:
                graphics.DrawLines(pen, new PointF[] {
                    new(cx-r*.82F,cy-r*.58F), new(cx-r*.23F,cy), new(cx-r*.82F,cy+r*.58F) });
                graphics.DrawLine(pen, cx, cy+r*.58F, cx+r*.86F, cy+r*.58F);
                break;
            case ModernButtonGlyph.Fold:
            case ModernButtonGlyph.Unfold:
                var rise = glyph == ModernButtonGlyph.Fold ? r*.3F : -r*.3F;
                graphics.DrawLines(pen, new PointF[] {
                    new(cx-r*.64F,cy+rise), new(cx,cy-rise), new(cx+r*.64F,cy+rise) });
                break;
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
        input.FontChanged += (_, _) =>
        {
            if (IsHandleCreated)
            {
                PerformLayout();
            }
        };
        Controls.Add(input);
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
        if (IsHandleCreated)
        {
            PerformLayout();
            Invalidate();
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        LayoutInput();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        if (IsHandleCreated)
        {
            LayoutInput();
        }
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        LayoutInput();
    }

    private void LayoutInput()
    {
        if (_layingOutInput ||
            !IsHandleCreated ||
            ClientSize.Width <= 0 ||
            ClientSize.Height <= 0)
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
            if (_input is ThemedComboBox themedCombo)
            {
                themedCombo.FitToContainerHeight(maximumHeight);
            }
            var preferredHeight = _input switch
            {
                TextBox textBox when !textBox.Multiline => textBox.PreferredHeight,
                ComboBox comboBox => comboBox.PreferredHeight,
                _ => maximumHeight
            };
            var height = Math.Min(maximumHeight, Math.Max(1, preferredHeight));
            var top = Math.Max(1, (ClientSize.Height - height) / 2);
            _input.SetBounds(left, top, width, height);
            if (_input is TextBox inputTextBox)
            {
                ApplyTextBoxMargins(inputTextBox);
            }

            // Native single-line inputs can normalize their own height after SetBounds.
            // Recenter using the resulting height so high-DPI glyphs keep equal breathing room.
            var centeredTop = Math.Max(1, (ClientSize.Height - _input.Height) / 2);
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
    private const int WmPrint = 0x0317;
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

    private int _containerHeightCap;

    public ThemedComboBox()
    {
        DrawMode = DrawMode.OwnerDrawFixed;
        IntegralHeight = false;
        FlatStyle = FlatStyle.Flat;
        UpdateItemMetrics();
    }

    internal void FitToContainerHeight(int availableHeight)
    {
        var normalized = availableHeight > 8 ? availableHeight : 0;
        if (_containerHeightCap == normalized)
        {
            return;
        }

        _containerHeightCap = normalized;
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
        var dropdownItemHeight = Math.Max(28, Font.Height + 8);
        var editItemHeight = _containerHeightCap > 8
            ? Math.Max(14, Math.Min(dropdownItemHeight, _containerHeightCap - 6))
            : dropdownItemHeight;
        if (ItemHeight != editItemHeight)
        {
            ItemHeight = editItemHeight;
        }

        DropDownHeight = dropdownItemHeight * 7;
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
        if (isComboBoxEdit && Parent is ModernInputShell && DropDownStyle == ComboBoxStyle.DropDownList)
        {
            // Full-height unclipped buffered text & chevron are rendered in WndProc so
            // high-DPI Win32 SM_CYEDGE edit margins never clip Chinese descenders.
            using var editFill = new SolidBrush(BackColor);
            e.Graphics.FillRectangle(editFill, e.Bounds);
            return;
        }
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

    private Bitmap? _editBitmapCache;
    private int _editBitmapKey;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _editBitmapCache?.Dispose();
            _editBitmapCache = null;
        }
        base.Dispose(disposing);
    }

    protected override void WndProc(ref Message m)
    {
        var interceptPrint = (m.Msg == WmPrint || m.Msg == WmPrintClient) &&
                             m.WParam != IntPtr.Zero &&
                             Parent is ModernInputShell &&
                             DropDownStyle == ComboBoxStyle.DropDownList &&
                             Width > 12 &&
                             Height > 8 &&
                             IsHandleCreated;
        if (!interceptPrint)
        {
            base.WndProc(ref m);
        }

        if ((m.Msg == WmPaint || interceptPrint) &&
            Parent is ModernInputShell &&
            DropDownStyle == ComboBoxStyle.DropDownList &&
            Width > 12 &&
            Height > 8 &&
            IsHandleCreated)
        {
            var itemText = SelectedIndex >= 0 && SelectedIndex < Items.Count
                ? GetItemText(Items[SelectedIndex]) ?? string.Empty
                : string.Empty;
            var key = HashCode.Combine(
                HashCode.Combine(Width, Height, SelectedIndex, Enabled, Focused, DroppedDown, DeviceDpi),
                HashCode.Combine(itemText, BackColor.ToArgb(), ForeColor.ToArgb(), ChevronColor.ToArgb(), FocusChevronColor.ToArgb(), Font.GetHashCode()));
            if (_editBitmapCache == null ||
                _editBitmapKey != key ||
                _editBitmapCache.Width != Width ||
                _editBitmapCache.Height != Height)
            {
                _editBitmapCache?.Dispose();
                var cache = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                using (var graphics = Graphics.FromImage(cache))
                {
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    var bounds = new Rectangle(0, 0, Width, Height);
                    using (var backBrush = new SolidBrush(BackColor))
                    {
                        graphics.FillRectangle(backBrush, bounds);
                    }

                    var dpiScale = Math.Max(1F, DeviceDpi / 96F);
                    var arrowAreaWidth = Math.Max(
                        SystemInformation.VerticalScrollBarWidth + 4,
                        (int)Math.Round(24 * dpiScale));

                    if (!string.IsNullOrEmpty(itemText))
                    {
                        var textBounds = new Rectangle(
                            3,
                            0,
                            Math.Max(1, Width - arrowAreaWidth - 5),
                            Height);
                        TextRenderer.DrawText(
                            graphics,
                            itemText,
                            Font,
                            textBounds,
                            Enabled ? ForeColor : ControlPaint.Dark(ForeColor),
                            TextFormatFlags.SingleLine |
                            TextFormatFlags.Left |
                            TextFormatFlags.VerticalCenter |
                            TextFormatFlags.EndEllipsis |
                            TextFormatFlags.NoPadding |
                            TextFormatFlags.NoPrefix |
                            TextFormatFlags.NoClipping);
                    }

                    var arrowRect = new Rectangle(Math.Max(0, Width - arrowAreaWidth), 0, arrowAreaWidth, Height);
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

                _editBitmapCache = cache;
                _editBitmapKey = key;
            }

            using var targetGraphics = interceptPrint
                ? Graphics.FromHdc(m.WParam)
                : Graphics.FromHwnd(Handle);
            targetGraphics.CompositingMode = CompositingMode.SourceCopy;
            targetGraphics.InterpolationMode = InterpolationMode.NearestNeighbor;
            targetGraphics.PixelOffsetMode = PixelOffsetMode.None;
            targetGraphics.DrawImageUnscaled(_editBitmapCache, 0, 0);
            if (interceptPrint)
            {
                m.Result = IntPtr.Zero;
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
        var lightSidebar = palette.SidebarColor.GetBrightness() >= 0.5F;
        _menuBackColor = palette.SidebarColor;
        _menuBackColorEnd = lightSidebar
            ? UiDesign.Blend(palette.SidebarColor, palette.SecondaryAccentColor, 0.05F)
            : UiDesign.Blend(palette.SidebarColor, palette.HeroEndColor, 0.22F);
        _menuTextColor = palette.SidebarTextColor;
        _menuSelectedColor = lightSidebar
            ? palette.SidebarSelectedColor
            : UiDesign.Blend(palette.SidebarSelectedColor, palette.AccentColor, 0.18F);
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

    private Bitmap? _pillSpriteCache;
    private int _pillSpriteKey;

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pillSpriteCache?.Dispose();
            _pillSpriteCache = null;
        }
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 1 || Height <= 1)
        {
            return;
        }

        UiDesign.PaintParentBackdrop(e.Graphics, this, e.ClipRectangle);
        var textRect = Rectangle.Inflate(ClientRectangle, -10, -2);
        var dotOffset = 0;
        if (ShowDot)
        {
            var dotSize = Math.Max(5, Math.Min(8, Height / 4));
            dotOffset = dotSize + 7;
        }

        var spriteKey = HashCode.Combine(Width, Height, FillColor.ToArgb(), StrokeColor.ToArgb(), ShowDot, DotColor.ToArgb());
        if (_pillSpriteCache == null ||
            _pillSpriteKey != spriteKey ||
            _pillSpriteCache.Width != Width ||
            _pillSpriteCache.Height != Height)
        {
            _pillSpriteCache?.Dispose();
            var sprite = new Bitmap(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(sprite))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                var bounds = new RectangleF(0.5F, 0.5F, Math.Max(1F, Width - 1F), Math.Max(1F, Height - 1F));
                using var path = UiDesign.CreateRoundedPath(bounds, Height / 2F);
                using (var brush = new SolidBrush(FillColor))
                {
                    g.FillPath(brush, path);
                }

                if (StrokeColor.A > 0)
                {
                    using var pen = new Pen(StrokeColor, 1F);
                    g.DrawPath(pen, path);
                }

                if (ShowDot)
                {
                    var dotSize = Math.Max(5, Math.Min(8, Height / 4));
                    var dotY = (Height - dotSize) / 2;
                    using var dotBrush = new SolidBrush(DotColor);
                    g.FillEllipse(dotBrush, textRect.Left, dotY, dotSize, dotSize);
                }
            }

            _pillSpriteCache = sprite;
            _pillSpriteKey = spriteKey;
        }

        e.Graphics.SmoothingMode = SmoothingMode.None;
        e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.None;
        e.Graphics.DrawImage(_pillSpriteCache, new Rectangle(0, 0, Width, Height), 0, 0, Width, Height, GraphicsUnit.Pixel);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;

        if (dotOffset > 0)
        {
            textRect.X += dotOffset;
            textRect.Width = Math.Max(1, textRect.Width - dotOffset);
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

internal sealed class BufferedViewportHostPanel : Panel, IBackdropPassthrough
{
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UseBackdropSurface { get; set; }

    public BufferedViewportHostPanel()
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

internal sealed class BufferedFlowLayoutPanel : FlowLayoutPanel, IBackdropPassthrough
{
    private const int WmHScroll = 0x0114;
    private const int WmVScroll = 0x0115;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int ScrollFrameIntervalMilliseconds = 8;
    private const int ScrollSettleDelayMilliseconds = 260;
    private const float LogicalWheelStepPixels = 80F;
    private const float SmoothWheelSpringOmega = 16.0F;
    private const float TouchpadSpringOmega = 28.0F;

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", ExactSpelling = true)]
    private static extern uint timeEndPeriod(uint uPeriod);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    private readonly record struct GlideCardSlot(Control Card, int LayoutX, int LayoutY, Size Size);
    private sealed class CardSpriteEntry(Bitmap sprite, Size size, int epoch)
    {
        public Bitmap Sprite { get; } = sprite;
        public Size Size { get; } = size;
        public int Epoch { get; } = epoch;
    }

    private readonly System.Windows.Forms.Timer _scrollFrameTimer;
    private readonly System.Windows.Forms.Timer _scrollSettleTimer;
    private readonly System.Windows.Forms.Timer _spritePrewarmTimer;
    private readonly System.Diagnostics.Stopwatch _glideStepClock = new();
    private readonly Dictionary<Control, CardSpriteEntry> _cardSprites = [];
    private readonly List<GlideCardSlot> _glideCards = [];
    private int[] _captureBlackScratch = [];
    private int[] _captureWhiteScratch = [];
    private ScrollGlideOverlay? _glideOverlay;
    private bool _highResTimerAcquired;
    private bool _capturingCardSprite;
    private bool _scrollFramePending;
    private bool _scrollInProgress;
    private bool _smoothGlideActive;
    private bool _glideOverlayShown;
    private bool _applyingScrollPosition;
    private bool _suspendSpriteInvalidation;
    private float _smoothCurrentY;
    private float _smoothTargetY;
    private float _smoothVelocityY;
    private float _activeSpringOmega = SmoothWheelSpringOmega;
    private int _scrollRefreshVersion;
    private int _spriteMutationEpoch = 1;
    private int _glideFrameCount;
    private int _lastSpriteViewportWidth = -1;

    public event EventHandler? ViewportChanged;

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool UseBackdropSurface { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? ScrollTrackColor { get; set; }

    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color? ScrollThumbColor { get; set; }

    internal bool IsScrollInProgress => _scrollInProgress;

    internal Control? GlideOverlayControl => _glideOverlay;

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
        _spritePrewarmTimer = new System.Windows.Forms.Timer
        {
            Interval = 220
        };
        _spritePrewarmTimer.Tick += HandleSpritePrewarmTick;
    }

    internal void SetSuspendSpriteInvalidation(bool suspend)
    {
        _suspendSpriteInvalidation = suspend;
        if (suspend)
        {
            _spritePrewarmTimer.Stop();
        }
    }

    internal void ScheduleSpritePrewarm(int delayMilliseconds = 220)
    {
        if (!_glideOverlayShown && !_suspendSpriteInvalidation && Visible && IsHandleCreated && !IsDisposed)
        {
            _spritePrewarmTimer.Stop();
            _spritePrewarmTimer.Interval = Math.Max(30, delayMilliseconds);
            _spritePrewarmTimer.Start();
        }
    }

    internal void InvalidateCardSprites()
    {
        unchecked
        {
            _spriteMutationEpoch++;
        }
        ScheduleSpritePrewarm(220);
    }

    internal void CancelSmoothGlide(bool clearSprites = false)
    {
        _scrollFrameTimer.Stop();
        _scrollSettleTimer.Stop();
        _spritePrewarmTimer.Stop();
        _smoothGlideActive = false;
        _scrollInProgress = false;
        _smoothVelocityY = 0F;
        HideGlideOverlay(commitScrollPosition: false);
        if (clearSprites)
        {
            ClearAllCardSprites();
        }
    }

    internal void CancelSmoothGlideAndClearSprites() => CancelSmoothGlide(clearSprites: true);

    internal void ReleaseCardSprite(Control control)
    {
        if (_cardSprites.Remove(control, out var entry))
        {
            entry.Sprite.Dispose();
        }
    }

    internal void ResetScrollPositionFast()
    {
        _scrollFrameTimer.Stop();
        _scrollSettleTimer.Stop();
        _smoothGlideActive = false;
        _scrollInProgress = false;
        _smoothCurrentY = 0F;
        _smoothTargetY = 0F;
        _smoothVelocityY = 0F;
        HideGlideOverlay(commitScrollPosition: false);
        if (!IsDisposed && IsHandleCreated && AutoScrollPosition != Point.Empty)
        {
            _applyingScrollPosition = true;
            try
            {
                AutoScrollPosition = Point.Empty;
            }
            finally
            {
                _applyingScrollPosition = false;
            }
        }
    }

    protected override void OnControlAdded(ControlEventArgs e)
    {
        base.OnControlAdded(e);
        if (!_suspendSpriteInvalidation)
        {
            ScheduleSpritePrewarm(220);
        }
    }

    protected override void OnControlRemoved(ControlEventArgs e)
    {
        if (!_suspendSpriteInvalidation && e.Control != null && _cardSprites.Remove(e.Control, out var entry))
        {
            entry.Sprite.Dispose();
        }
        base.OnControlRemoved(e);
        if (!_suspendSpriteInvalidation)
        {
            ScheduleSpritePrewarm(220);
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (_glideOverlayShown)
        {
            CommitAndHideGlideOverlay();
        }
        if (Width != _lastSpriteViewportWidth)
        {
            _lastSpriteViewportWidth = Width;
            ClearAllCardSprites();
        }
        ScheduleSpritePrewarm(220);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        if (!_applyingScrollPosition && !_glideOverlayShown && !_suspendSpriteInvalidation)
        {
            ScheduleSpritePrewarm(220);
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (UseBackdropSurface && UiDesign.TryPaintBackdrop(e.Graphics, this, e.ClipRectangle))
        {
            return;
        }

        base.OnPaintBackground(e);
    }

    protected override void WndProc(ref Message m)
    {
        if ((m.Msg == WmVScroll || m.Msg == WmHScroll) &&
            !_applyingScrollPosition &&
            Visible &&
            IsHandleCreated &&
            !IsDisposed)
        {
            if (_glideOverlayShown)
            {
                HideGlideOverlay(commitScrollPosition: false);
            }
            var before = AutoScrollPosition;
            var usedAtomicRedraw = NativeWindowTheme.CanSuspendRedraw(this);
            _applyingScrollPosition = true;
            try
            {
                base.WndProc(ref m);
            }
            finally
            {
                _applyingScrollPosition = false;
            }

            if (AutoScrollPosition != before)
            {
                var syncedY = Math.Max(0, -AutoScrollPosition.Y);
                _smoothCurrentY = syncedY;
                _smoothTargetY = syncedY;
                _smoothVelocityY = 0F;
                _smoothGlideActive = false;
                _scrollInProgress = true;
                _scrollSettleTimer.Stop();
                _scrollSettleTimer.Start();
                ViewportChanged?.Invoke(this, EventArgs.Empty);
                if (usedAtomicRedraw)
                {
                    NativeWindowTheme.FlushViewportNow(this);
                }
                else
                {
                    InvalidateVisibleViewport(flush: Visible);
                }
            }
            return;
        }

        base.WndProc(ref m);
    }

    protected override void OnScroll(ScrollEventArgs se)
    {
        base.OnScroll(se);
        if (!_applyingScrollPosition)
        {
            QueueScrollRefresh();
        }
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
            _smoothGlideActive = false;
            return false;
        }

        var dpiScale = Math.Max(1F, DeviceDpi / 96F);
        var wheelUnit = Math.Max(1, SystemInformation.MouseWheelScrollDelta);
        var stepPixels = LogicalWheelStepPixels * dpiScale;
        var deltaPixels = -(wheelDelta / (float)wheelUnit) * stepPixels;
        if (MathF.Abs(deltaPixels) < 0.25F)
        {
            return true;
        }

        _activeSpringOmega = Math.Abs(wheelDelta) >= (int)(wheelUnit * 0.75F)
            ? SmoothWheelSpringOmega
            : TouchpadSpringOmega;

        var actualY = _glideOverlayShown
            ? _smoothCurrentY
            : (float)Math.Max(0, -AutoScrollPosition.Y);
        if (!_smoothGlideActive && !_glideOverlayShown)
        {
            _smoothCurrentY = actualY;
            _smoothTargetY = actualY;
            _smoothVelocityY = 0F;
        }
        else if ((deltaPixels > 0F && (_smoothTargetY < _smoothCurrentY - 1F || _smoothVelocityY < -10F)) ||
                 (deltaPixels < 0F && (_smoothTargetY > _smoothCurrentY + 1F || _smoothVelocityY > 10F)))
        {
            // Shed opposite-direction momentum immediately so wheel reversal feels instant.
            _smoothTargetY = _smoothCurrentY;
            _smoothVelocityY = 0F;
        }

        var nextTargetY = Math.Clamp(_smoothTargetY + deltaPixels, 0F, maxScrollY);
        if (MathF.Abs(nextTargetY - actualY) < 0.5F && !_smoothGlideActive)
        {
            return true;
        }

        _smoothTargetY = nextTargetY;
        _scrollInProgress = true;
        _scrollSettleTimer.Stop();
        _scrollSettleTimer.Start();

        if (!_smoothGlideActive)
        {
            _smoothGlideActive = true;
            _glideStepClock.Restart();
            if (CanUseGlideCompositor())
            {
                EnsureGlideOverlayShown();
            }
            StepSmoothGlide(initialKick: true);
        }

        if (_smoothGlideActive && !_scrollFrameTimer.Enabled)
        {
            _scrollFrameTimer.Start();
        }
        return true;
    }

    private void StepSmoothGlide(bool initialKick)
    {
        if (!AutoScroll || IsDisposed || Disposing || !IsHandleCreated)
        {
            _smoothGlideActive = false;
            _smoothVelocityY = 0F;
            _scrollFrameTimer.Stop();
            ReleaseHighResTimer();
            return;
        }

        var maxScrollY = Math.Max(0, DisplayRectangle.Height - ClientSize.Height);
        _smoothTargetY = Math.Clamp(_smoothTargetY, 0F, maxScrollY);
        var displacement = _smoothCurrentY - _smoothTargetY;
        if (MathF.Abs(displacement) <= 0.45F && MathF.Abs(_smoothVelocityY) <= 10F)
        {
            _smoothCurrentY = _smoothTargetY;
            _smoothVelocityY = 0F;
            _smoothGlideActive = false;
            ReleaseHighResTimer();
            if (_glideOverlayShown)
            {
                RenderGlideOverlayFrame();
                _scrollSettleTimer.Stop();
                _scrollSettleTimer.Start();
            }
            else
            {
                ApplyScrollPositionY((int)MathF.Round(_smoothTargetY));
            }
            return;
        }

        // Exact analytical critically damped spring (zeta = 1.0): soft ease-in, silky velocity
        // continuity across consecutive wheel notches, and zero-overshoot feather landing.
        var dtSeconds = initialKick
            ? 0.010F
            : Math.Clamp((float)_glideStepClock.Elapsed.TotalSeconds, 0.003F, 0.040F);
        if (!initialKick)
        {
            _glideStepClock.Restart();
        }

        var omega = _activeSpringOmega;
        var exp = MathF.Exp(-omega * dtSeconds);
        var temp = (_smoothVelocityY + (omega * displacement)) * dtSeconds;
        var nextDisplacement = (displacement + temp) * exp;
        var nextVelocity = (_smoothVelocityY - (omega * temp)) * exp;

        _smoothCurrentY = Math.Clamp(_smoothTargetY + nextDisplacement, 0F, maxScrollY);
        _smoothVelocityY = (_smoothCurrentY <= 0.01F && nextVelocity < 0F) ||
                           (_smoothCurrentY >= maxScrollY - 0.01F && nextVelocity > 0F)
            ? 0F
            : nextVelocity;

        if (_glideOverlayShown)
        {
            RenderGlideOverlayFrame();
            _scrollSettleTimer.Stop();
            _scrollSettleTimer.Start();
            return;
        }

        var targetIntY = (int)MathF.Round(_smoothCurrentY);
        var currentIntY = Math.Max(0, -AutoScrollPosition.Y);
        if (initialKick && targetIntY == currentIntY && MathF.Abs(_smoothTargetY - currentIntY) >= 1F)
        {
            targetIntY = Math.Clamp(currentIntY + (_smoothTargetY > currentIntY ? 1 : -1), 0, maxScrollY);
            _smoothCurrentY = targetIntY;
        }

        if (targetIntY != currentIntY)
        {
            ApplyScrollPositionY(targetIntY);
            _scrollSettleTimer.Stop();
            _scrollSettleTimer.Start();
        }
    }

    private void ApplyScrollPositionY(int targetY)
    {
        if (!AutoScroll || IsDisposed || Disposing || !IsHandleCreated)
        {
            return;
        }

        var maxScrollY = Math.Max(0, DisplayRectangle.Height - ClientSize.Height);
        var clampedTargetY = Math.Clamp(targetY, 0, maxScrollY);
        var currentY = Math.Max(0, -AutoScrollPosition.Y);
        if (clampedTargetY == currentY)
        {
            return;
        }

        var currentX = Math.Max(0, -AutoScrollPosition.X);
        var useViewportFlush = Visible && NativeWindowTheme.CanSuspendRedraw(this);
        _applyingScrollPosition = true;
        try
        {
            AutoScrollPosition = new Point(currentX, clampedTargetY);
        }
        finally
        {
            _applyingScrollPosition = false;
        }

        unchecked
        {
            _scrollRefreshVersion++;
        }
        ViewportChanged?.Invoke(this, EventArgs.Empty);
        if (useViewportFlush)
        {
            NativeWindowTheme.FlushViewportNow(this);
        }
        else
        {
            InvalidateVisibleViewport(flush: false);
        }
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
        if (_smoothGlideActive)
        {
            StepSmoothGlide(initialKick: false);
            if (!_smoothGlideActive && !_scrollFramePending)
            {
                _scrollFrameTimer.Stop();
            }
            return;
        }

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
        InvalidateVisibleViewport(flush: Visible);
    }

    private void HandleScrollSettled(object? sender, EventArgs e)
    {
        if (_smoothGlideActive)
        {
            return;
        }

        _scrollSettleTimer.Stop();
        _scrollFrameTimer.Stop();
        _scrollFramePending = false;
        ReleaseHighResTimer();
        if (_glideOverlayShown)
        {
            CommitAndHideGlideOverlay();
        }
        _scrollInProgress = false;
        if (IsDisposed || Disposing || !IsHandleCreated)
        {
            return;
        }

        ViewportChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _scrollFrameTimer.Stop();
            _scrollSettleTimer.Stop();
            _spritePrewarmTimer.Stop();
            ReleaseHighResTimer();
            _smoothGlideActive = false;
            _glideOverlayShown = false;
            _scrollInProgress = false;
            _scrollFrameTimer.Tick -= HandleScrollFrame;
            _scrollSettleTimer.Tick -= HandleScrollSettled;
            _spritePrewarmTimer.Tick -= HandleSpritePrewarmTick;
            _scrollFrameTimer.Dispose();
            _scrollSettleTimer.Dispose();
            _spritePrewarmTimer.Dispose();
            if (_glideOverlay != null)
            {
                _glideOverlay.Parent?.Controls.Remove(_glideOverlay);
                _glideOverlay.Dispose();
                _glideOverlay = null;
            }
            ClearAllCardSprites();
        }
        base.Dispose(disposing);
    }

    private bool CanUseGlideCompositor() =>
        OperatingSystem.IsWindows() &&
         !_capturingCardSprite &&
        Visible &&
        IsHandleCreated &&
        !IsDisposed &&
        Width > 16 &&
        Height > 16 &&
        Controls.Count > 0 &&
        Parent is BufferedViewportHostPanel { Visible: true, IsHandleCreated: true } &&
        TopLevelControl is Form { Visible: true, WindowState: not FormWindowState.Minimized };

    private void AcquireHighResTimer()
    {
        if (_highResTimerAcquired || !OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            _ = timeBeginPeriod(1);
            _highResTimerAcquired = true;
        }
        catch
        {
            // Optional multimedia timer boost only.
        }
    }

    private void ReleaseHighResTimer()
    {
        if (!_highResTimerAcquired || !OperatingSystem.IsWindows())
        {
            return;
        }

        _highResTimerAcquired = false;
        try
        {
            _ = timeEndPeriod(1);
        }
        catch
        {
            // Optional multimedia timer boost only.
        }
    }

    private void HandleSpritePrewarmTick(object? sender, EventArgs e)
    {
        _spritePrewarmTimer.Stop();
        if (_scrollInProgress || _glideOverlayShown || _suspendSpriteInvalidation || !CanUseGlideCompositor())
        {
            return;
        }

        // Prune disposed controls lazily so sprites for cached tabs stay warm across switches.
        if (_cardSprites.Count > 0)
        {
            List<Control>? deadKeys = null;
            foreach (var pair in _cardSprites)
            {
                if (pair.Key.IsDisposed)
                {
                    (deadKeys ??= []).Add(pair.Key);
                }
            }
            if (deadKeys != null)
            {
                foreach (var dead in deadKeys)
                {
                    if (_cardSprites.Remove(dead, out var deadEntry))
                    {
                        deadEntry.Sprite.Dispose();
                    }
                }
            }
        }

        var scrollOffsetY = Math.Max(0, -AutoScrollPosition.Y);
        var prewarmLimitBottom = scrollOffsetY + ClientSize.Height + 360;
        var prewarmTop = Math.Max(0, scrollOffsetY - 180);
        var capturedOne = false;
        var hasMoreUncached = false;
        foreach (Control card in Controls)
        {
            if (!card.Visible || card.IsDisposed || !card.IsHandleCreated || card.Width <= 1 || card.Height <= 1)
            {
                continue;
            }

            var layoutY = card.Top + scrollOffsetY;
            if (layoutY + card.Height < prewarmTop || layoutY > prewarmLimitBottom)
            {
                continue;
            }

            if (_cardSprites.TryGetValue(card, out var existing) &&
                existing.Size == card.Size &&
                existing.Epoch == _spriteMutationEpoch)
            {
                continue;
            }

            if (!capturedOne)
            {
                _ = GetOrCreateCardSprite(card);
                capturedOne = true;
            }
            else
            {
                hasMoreUncached = true;
                break;
            }
        }

        if (hasMoreUncached && !_scrollInProgress && !_glideOverlayShown && !_suspendSpriteInvalidation && !IsDisposed)
        {
            _spritePrewarmTimer.Interval = 55;
            _spritePrewarmTimer.Start();
        }
    }

    private void EnsureGlideOverlayShown()
    {
        if (Parent is not BufferedViewportHostPanel host)
        {
            return;
        }

        if (_glideOverlay == null || _glideOverlay.IsDisposed)
        {
            _glideOverlay = new ScrollGlideOverlay(this)
            {
                Visible = false,
                Name = "ScrollGlideOverlay"
            };
            host.Controls.Add(_glideOverlay);
        }

        SnapshotGlideCardSlots();
        WarmVisibleGlideSprites(_smoothCurrentY, lookaheadPixels: 180);
        _glideOverlay.Bounds = Bounds;
        if (!_glideOverlayShown)
        {
            _glideOverlayShown = true;
            _glideOverlay.Visible = true;
            _glideOverlay.BringToFront();
        }
        AcquireHighResTimer();
    }

    private void SnapshotGlideCardSlots()
    {
        _glideCards.Clear();
        var scrollOffsetX = Math.Max(0, -AutoScrollPosition.X);
        var scrollOffsetY = Math.Max(0, -AutoScrollPosition.Y);
        foreach (Control card in Controls)
        {
            if (!card.Visible || card.IsDisposed || !card.IsHandleCreated || card.Width <= 1 || card.Height <= 1)
            {
                continue;
            }

            _glideCards.Add(new GlideCardSlot(
                card,
                card.Left + scrollOffsetX,
                card.Top + scrollOffsetY,
                card.Size));
        }
    }

    private void WarmVisibleGlideSprites(float scrollY, int lookaheadPixels)
    {
        var viewTop = (int)MathF.Floor(scrollY) - 60;
        var viewBottom = (int)MathF.Ceiling(scrollY) + ClientSize.Height + lookaheadPixels;
        foreach (var slot in _glideCards)
        {
            if (slot.LayoutY + slot.Size.Height < viewTop || slot.LayoutY > viewBottom)
            {
                continue;
            }

            _ = GetOrCreateCardSprite(slot.Card);
        }
    }

    private void RenderGlideOverlayFrame()
    {
        if (!_glideOverlayShown || _glideOverlay == null || _glideOverlay.IsDisposed || !_glideOverlay.IsHandleCreated)
        {
            return;
        }

        WarmVisibleGlideSprites(_smoothCurrentY, lookaheadPixels: 80);
        unchecked
        {
            _glideFrameCount++;
        }
        _glideOverlay.Invalidate();
        _glideOverlay.Update();
    }

    private void CommitAndHideGlideOverlay()
    {
        if (!_glideOverlayShown)
        {
            return;
        }

        var targetY = (int)MathF.Round(_smoothCurrentY);
        var maxScrollY = Math.Max(0, DisplayRectangle.Height - ClientSize.Height);
        var clampedTargetY = Math.Clamp(targetY, 0, maxScrollY);
        var currentY = Math.Max(0, -AutoScrollPosition.Y);
        var moved = false;
        if (clampedTargetY != currentY && AutoScroll && !IsDisposed && IsHandleCreated)
        {
            var currentX = Math.Max(0, -AutoScrollPosition.X);
            _applyingScrollPosition = true;
            try
            {
                AutoScrollPosition = new Point(currentX, clampedTargetY);
            }
            finally
            {
                _applyingScrollPosition = false;
            }
            unchecked
            {
                _scrollRefreshVersion++;
            }
            moved = true;
        }

        // Hide the sibling overlay BEFORE flushing the viewport; while _glideOverlay is
        // visible in front of this panel, WS_CLIPCHILDREN clips out FlushViewportNow(this).
        HideGlideOverlay(commitScrollPosition: false);
        if (moved)
        {
            NativeWindowTheme.FlushViewportNow(this);
        }
    }

    private void HideGlideOverlay(bool commitScrollPosition)
    {
        if (commitScrollPosition && _glideOverlayShown)
        {
            CommitAndHideGlideOverlay();
            return;
        }

        _glideOverlayShown = false;
        ReleaseHighResTimer();
        if (_glideOverlay is { IsDisposed: false })
        {
            _glideOverlay.Visible = false;
        }
    }

    private void HandleOverlayMouseDown(MouseEventArgs e)
    {
        _smoothGlideActive = false;
        _smoothVelocityY = 0F;
        _scrollFrameTimer.Stop();
        _scrollSettleTimer.Stop();
        CommitAndHideGlideOverlay();
        _scrollInProgress = false;
        ViewportChanged?.Invoke(this, EventArgs.Empty);

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var screenPt = PointToScreen(e.Location);
        var nativeScreen = new NativePoint { X = screenPt.X, Y = screenPt.Y };
        var targetHwnd = WindowFromPoint(nativeScreen);
        if (targetHwnd != IntPtr.Zero && targetHwnd != _glideOverlay?.Handle)
        {
            var clientPt = nativeScreen;
            if (ScreenToClient(targetHwnd, ref clientPt))
            {
                var lParam = (IntPtr)(((clientPt.Y & 0xFFFF) << 16) | (clientPt.X & 0xFFFF));
                var msg = e.Button == MouseButtons.Right ? WmRButtonDown : WmLButtonDown;
                var wParam = (IntPtr)(e.Button == MouseButtons.Right ? 0x0002 : 0x0001);
                _ = PostMessage(targetHwnd, msg, wParam, lParam);
            }
        }
    }

    private Bitmap? GetOrCreateCardSprite(Control card)
    {
        if (card.IsDisposed || !card.IsHandleCreated || card.Width <= 1 || card.Height <= 1)
        {
            return null;
        }

        if (_cardSprites.TryGetValue(card, out var existing) &&
            existing.Size == card.Size &&
            existing.Epoch == _spriteMutationEpoch)
        {
            return existing.Sprite;
        }

        existing?.Sprite.Dispose();
        var captured = CaptureCardTranslucentSprite(card);
        if (captured == null)
        {
            return null;
        }

        _cardSprites[card] = new CardSpriteEntry(captured, card.Size, _spriteMutationEpoch);
        return captured;
    }

    private Bitmap? CaptureCardTranslucentSprite(Control card)
    {
        var w = card.Width;
        var h = card.Height;
        if (w <= 1 || h <= 1 || _capturingCardSprite)
        {
            return null;
        }

        _capturingCardSprite = true;
        try
        {
            var rect = new Rectangle(0, 0, w, h);
            using var bmpBlack = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            using var bmpWhite = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
            try
            {
                UiDesign.CaptureSolidBackdropColor = Color.Black;
                card.DrawToBitmap(bmpBlack, rect);
                UiDesign.CaptureSolidBackdropColor = Color.White;
                card.DrawToBitmap(bmpWhite, rect);
            }
            finally
            {
                UiDesign.CaptureSolidBackdropColor = null;
            }

            var sprite = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            var pixelCount = w * h;
            if (_captureBlackScratch.Length < pixelCount)
            {
                _captureBlackScratch = new int[pixelCount];
            }
            if (_captureWhiteScratch.Length < pixelCount)
            {
                _captureWhiteScratch = new int[pixelCount];
            }

            var bData = bmpBlack.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var wData = bmpWhite.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            var sData = sprite.LockBits(rect, System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try
            {
                Marshal.Copy(bData.Scan0, _captureBlackScratch, 0, pixelCount);
                Marshal.Copy(wData.Scan0, _captureWhiteScratch, 0, pixelCount);
                var blackBuf = _captureBlackScratch;
                var whiteBuf = _captureWhiteScratch;
                for (var i = 0; i < pixelCount; i++)
                {
                    var bPx = blackBuf[i];
                    var wPx = whiteBuf[i];
                    var bR = (bPx >> 16) & 0xFF;
                    var bG = (bPx >> 8) & 0xFF;
                    var bB = bPx & 0xFF;
                    var wR = (wPx >> 16) & 0xFF;
                    var wG = (wPx >> 8) & 0xFF;
                    var wB = wPx & 0xFF;
                    var alpha = 255 - (((wR - bR) + (wG - bG) + (wB - bB) + 1) / 3);
                    if (alpha <= 0)
                    {
                        blackBuf[i] = 0;
                        continue;
                    }
                    if (alpha > 255)
                    {
                        alpha = 255;
                    }
                    var pR = bR <= alpha ? bR : alpha;
                    var pG = bG <= alpha ? bG : alpha;
                    var pB = bB <= alpha ? bB : alpha;
                    blackBuf[i] = (alpha << 24) | (pR << 16) | (pG << 8) | pB;
                }
                Marshal.Copy(blackBuf, 0, sData.Scan0, pixelCount);
            }
            finally
            {
                bmpBlack.UnlockBits(bData);
                bmpWhite.UnlockBits(wData);
                sprite.UnlockBits(sData);
            }

            return sprite;
        }
        catch
        {
            return null;
        }
        finally
        {
            _capturingCardSprite = false;
        }
    }

    private void ClearAllCardSprites()
    {
        foreach (var entry in _cardSprites.Values)
        {
            entry.Sprite.Dispose();
        }
        _cardSprites.Clear();
    }

    private void PaintGlideOverlaySurface(Graphics g)
    {
        var fullBounds = new Rectangle(0, 0, Width, Height);
        if (!UseBackdropSurface || !UiDesign.TryPaintBackdrop(g, this, fullBounds))
        {
            g.Clear(BackColor);
        }

        var viewportWidth = Math.Max(1, ClientSize.Width);
        var viewportHeight = Math.Max(1, ClientSize.Height);
        var scrollY = (int)MathF.Round(_smoothCurrentY);

        var prevClip = g.Clip;
        var prevSmoothing = g.SmoothingMode;
        var prevInterpolation = g.InterpolationMode;
        var prevPixelOffset = g.PixelOffsetMode;
        var prevCompositing = g.CompositingMode;
        g.SetClip(new Rectangle(0, 0, viewportWidth, viewportHeight));
        g.SmoothingMode = SmoothingMode.None;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.None;
        g.CompositingMode = CompositingMode.SourceOver;
        try
        {
            foreach (var slot in _glideCards)
            {
                var drawY = slot.LayoutY - scrollY;
                if (drawY + slot.Size.Height <= 0 || drawY >= viewportHeight)
                {
                    continue;
                }

                var sprite = GetOrCreateCardSprite(slot.Card);
                if (sprite == null)
                {
                    continue;
                }

                g.DrawImage(
                    sprite,
                    new Rectangle(slot.LayoutX, drawY, sprite.Width, sprite.Height),
                    0,
                    0,
                    sprite.Width,
                    sprite.Height,
                    GraphicsUnit.Pixel);
            }
        }
        finally
        {
            g.CompositingMode = prevCompositing;
            g.PixelOffsetMode = prevPixelOffset;
            g.InterpolationMode = prevInterpolation;
            g.SmoothingMode = prevSmoothing;
            g.Clip = prevClip;
        }

        // Draw matching scrollbar track & smooth proportional thumb along the right gutter
        var sbWidth = Width - viewportWidth;
        var totalHeight = DisplayRectangle.Height;
        var maxScrollY = Math.Max(0, totalHeight - viewportHeight);
        if (sbWidth >= 6 && maxScrollY > 0 && totalHeight > 0)
        {
            var dark = BackColor.GetBrightness() < 0.45F;
            var trackColor = ScrollTrackColor ?? (dark
                ? Color.FromArgb(200, 14, 13, 22)
                : Color.FromArgb(235, 245, 246, 248));
            var thumbColor = ScrollThumbColor ?? (dark
                ? Color.FromArgb(180, 164, 152, 210)
                : Color.FromArgb(210, 188, 194, 204));
            var trackRect = new Rectangle(viewportWidth, 0, sbWidth, Height);
            using (var trackBrush = new SolidBrush(trackColor))
            {
                g.FillRectangle(trackBrush, trackRect);
            }

            var dpiScale = Math.Max(1F, DeviceDpi / 96F);
            var inset = Math.Max(2, (int)MathF.Round(3F * dpiScale));
            var trackUsable = Math.Max(24, Height - (inset * 2));
            var thumbHeight = Math.Clamp((int)MathF.Round((float)viewportHeight / totalHeight * trackUsable), (int)(28F * dpiScale), trackUsable);
            var thumbTravel = Math.Max(0, trackUsable - thumbHeight);
            var ratio = Math.Clamp(_smoothCurrentY / maxScrollY, 0F, 1F);
            var thumbTop = inset + (ratio * thumbTravel);
            var thumbWidth = Math.Max(4F, sbWidth - (inset * 2F));
            var thumbBounds = new RectangleF(viewportWidth + ((sbWidth - thumbWidth) / 2F), thumbTop, thumbWidth, thumbHeight);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var thumbBrush = new SolidBrush(thumbColor);
            g.FillRoundedRectangle(thumbBrush, thumbBounds, thumbWidth / 2F);
        }
    }

    private sealed class ScrollGlideOverlay : Control
    {
        private readonly BufferedFlowLayoutPanel _owner;

        public ScrollGlideOverlay(BufferedFlowLayoutPanel owner)
        {
            _owner = owner;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.UserPaint |
                ControlStyles.Opaque,
                true);
            UpdateStyles();
        }

        protected override void OnPaintBackground(PaintEventArgs pevent)
        {
            // Opaque + AllPaintingInWmPaint: full surface painted in OnPaint.
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            _owner.PaintGlideOverlaySurface(e.Graphics);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            _owner.HandleOverlayMouseDown(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            if (e.Delta != 0 && _owner.ScrollByMouseWheelDelta(e.Delta))
            {
                if (e is HandledMouseEventArgs handled)
                {
                    handled.Handled = true;
                }
                return;
            }
            base.OnMouseWheel(e);
        }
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
    private const uint RdwErase = 0x0004;
    private const uint RdwAllChildren = 0x0080;
    private const uint RdwUpdateNow = 0x0100;

    internal static IDisposable EmptyRedrawScope => RedrawScope.Empty;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(
        IntPtr windowHandle,
        IntPtr updateRectangle,
        IntPtr updateRegion,
        uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(
        IntPtr windowHandle,
        ref NativeRect updateRectangle,
        IntPtr updateRegion,
        uint flags);

    internal static bool CanSuspendRedraw(Control control)
    {
        if (control is Form ||
            control.TopLevelControl is not Form hostForm ||
            ReferenceEquals(hostForm, control))
        {
            return false;
        }

        return ShouldSuspendRedraw(isTopLevelWindow: false) &&
               OperatingSystem.IsWindows() &&
               !control.IsDisposed &&
               control.IsHandleCreated &&
               hostForm.Visible;
    }

    private static readonly Dictionary<IntPtr, int> SuspendDepthByHandle = [];

    internal static bool IsRedrawSuspended(Control? control)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        lock (SuspendDepthByHandle)
        {
            if (SuspendDepthByHandle.Count == 0)
            {
                return false;
            }

            for (var current = control; current != null; current = current.Parent)
            {
                if (!current.IsDisposed &&
                    current.IsHandleCreated &&
                    SuspendDepthByHandle.TryGetValue(current.Handle, out var depth) &&
                    depth > 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static IDisposable SuspendRedraw(Control control) =>
        CanSuspendRedraw(control) ? new RedrawScope(control) : RedrawScope.Empty;

    public static void FlushViewportNow(Control control)
    {
        if (!OperatingSystem.IsWindows() ||
            control.IsDisposed ||
            !control.IsHandleCreated)
        {
            return;
        }

        var clientSize = control.ClientSize;
        if (clientSize.Width <= 0 || clientSize.Height <= 0)
        {
            return;
        }

        var viewportRect = new NativeRect
        {
            Left = 0,
            Top = 0,
            Right = clientSize.Width,
            Bottom = clientSize.Height
        };
        _ = RedrawWindow(
            control.Handle,
            ref viewportRect,
            IntPtr.Zero,
            RdwInvalidate | RdwAllChildren | RdwUpdateNow);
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
            var shouldSendSuspend = false;
            lock (SuspendDepthByHandle)
            {
                var nextDepth = SuspendDepthByHandle.GetValueOrDefault(_windowHandle) + 1;
                SuspendDepthByHandle[_windowHandle] = nextDepth;
                shouldSendSuspend = nextDepth == 1;
            }
            if (shouldSendSuspend)
            {
                _ = SendMessage(_windowHandle, WmSetRedraw, IntPtr.Zero, IntPtr.Zero);
            }
        }

        public void Dispose()
        {
            var control = Interlocked.Exchange(ref _control, null);
            if (control == null)
            {
                return;
            }

            var shouldResume = false;
            lock (SuspendDepthByHandle)
            {
                if (SuspendDepthByHandle.TryGetValue(_windowHandle, out var depth))
                {
                    if (depth <= 1)
                    {
                        SuspendDepthByHandle.Remove(_windowHandle);
                        shouldResume = true;
                    }
                    else
                    {
                        SuspendDepthByHandle[_windowHandle] = depth - 1;
                    }
                }
            }

            if (!shouldResume || control.IsDisposed || !control.IsHandleCreated)
            {
                return;
            }

            _ = SendMessage(_windowHandle, WmSetRedraw, new IntPtr(1), IntPtr.Zero);
            var clientSize = control.ClientSize;
            if (clientSize.Width > 0 && clientSize.Height > 0)
            {
                var viewportRect = new NativeRect
                {
                    Left = 0,
                    Top = 0,
                    Right = clientSize.Width,
                    Bottom = clientSize.Height
                };
                _ = RedrawWindow(
                    _windowHandle,
                    ref viewportRect,
                    IntPtr.Zero,
                    RdwInvalidate | RdwErase | RdwAllChildren | RdwUpdateNow);
            }
            else
            {
                _ = RedrawWindow(
                    _windowHandle,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    RdwInvalidate | RdwErase | RdwAllChildren | RdwUpdateNow);
            }
        }
    }
}
