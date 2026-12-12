using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace CodexAccountManager;

/// <summary>
/// 紫晶星环 (Amethyst Orbit) &amp; 星梦浅色 (Dreamy Starlight Day) workspace backdrop renderer.
/// Static scene layers (nebula, stars, planet/moon) are rendered once per resize/theme, while
/// live shooting meteors are composited incrementally onto dirty rectangles at ~30 FPS.
/// </summary>
internal static class AmethystThemeArtwork
{
    internal static readonly Color Canvas = Color.FromArgb(11, 10, 18);
    internal static readonly Color CanvasLight = Color.FromArgb(223, 219, 248);
    private const string NebulaAsset = "amethyst-nebula.jpg";
    private const string NebulaLightAsset = "amethyst-nebula-light.jpg";
    private const string PlanetAsset = "amethyst-orbit.png";
    private const float PlanetBoxPixels = 1800F;
    private const float PlanetPaddingPixels = 120F;
    private static Bitmap? _nebula;
    private static Bitmap? _nebulaLight;
    private static Bitmap? _planet;
    private static bool _loaded;

    private readonly record struct AnimatedMeteorSpec(
        float StartX,
        float StartY,
        float TravelWidthRatio,
        float TailLogicalLength,
        float CycleSeconds,
        float PhaseOffset,
        float ActiveDuty,
        float PeakOpacity,
        float LogicalWidth);

    // 16 staggered cyclic trajectories across header sky, middle workspace, and lower sky so
    // 5-7 shooting meteors are smoothly streaking down-left at -34° at every moment.
    private static readonly AnimatedMeteorSpec[] DarkAnimatedMeteors =
    [
        new(0.46F, -0.02F, 0.34F, 152F, 4.1F, 0.02F, 0.48F, 0.94F, 1.65F),
        new(0.72F, -0.03F, 0.38F, 168F, 4.8F, 0.14F, 0.46F, 0.96F, 1.72F),
        new(0.96F, 0.02F,  0.42F, 176F, 5.3F, 0.27F, 0.46F, 0.92F, 1.66F),
        new(0.32F, 0.01F,  0.28F, 134F, 4.5F, 0.39F, 0.45F, 0.86F, 1.50F),
        new(1.04F, 0.14F,  0.44F, 184F, 5.0F, 0.51F, 0.48F, 0.94F, 1.70F),
        new(0.60F, 0.06F,  0.36F, 158F, 3.8F, 0.63F, 0.46F, 0.90F, 1.60F),
        new(0.86F, 0.18F,  0.40F, 170F, 5.6F, 0.74F, 0.45F, 0.88F, 1.58F),
        new(1.06F, 0.30F,  0.45F, 188F, 4.6F, 0.85F, 0.48F, 0.92F, 1.68F),
        new(0.54F, 0.24F,  0.35F, 148F, 5.2F, 0.08F, 0.44F, 0.84F, 1.52F),
        new(0.78F, 0.36F,  0.38F, 166F, 4.3F, 0.21F, 0.46F, 0.88F, 1.60F),
        new(1.04F, 0.48F,  0.42F, 178F, 5.8F, 0.33F, 0.45F, 0.86F, 1.58F),
        new(0.44F, 0.44F,  0.32F, 142F, 4.9F, 0.46F, 0.44F, 0.82F, 1.48F),
        new(0.92F, 0.56F,  0.40F, 174F, 4.4F, 0.58F, 0.47F, 0.90F, 1.62F),
        new(0.68F, 0.54F,  0.36F, 156F, 5.5F, 0.69F, 0.45F, 0.85F, 1.54F),
        new(1.02F, 0.68F,  0.38F, 168F, 4.7F, 0.81F, 0.46F, 0.88F, 1.58F),
        new(0.58F, 0.66F,  0.34F, 146F, 5.4F, 0.93F, 0.44F, 0.82F, 1.48F)
    ];

    private static readonly AnimatedMeteorSpec[] LightAnimatedMeteors =
    [
        new(0.48F, -0.02F, 0.32F, 140F, 4.4F, 0.04F, 0.46F, 0.92F, 1.55F),
        new(0.76F, -0.02F, 0.36F, 152F, 5.1F, 0.19F, 0.46F, 0.94F, 1.60F),
        new(0.98F, 0.04F,  0.38F, 158F, 4.7F, 0.34F, 0.46F, 0.90F, 1.54F),
        new(0.34F, 0.02F,  0.28F, 128F, 5.4F, 0.49F, 0.44F, 0.86F, 1.45F),
        new(1.04F, 0.18F,  0.40F, 164F, 4.2F, 0.62F, 0.47F, 0.92F, 1.58F),
        new(0.64F, 0.16F,  0.34F, 144F, 5.6F, 0.76F, 0.45F, 0.88F, 1.50F),
        new(0.92F, 0.34F,  0.38F, 156F, 4.9F, 0.88F, 0.46F, 0.88F, 1.52F),
        new(0.54F, 0.38F,  0.32F, 138F, 5.3F, 0.12F, 0.44F, 0.84F, 1.46F),
        new(1.02F, 0.50F,  0.38F, 154F, 4.6F, 0.41F, 0.46F, 0.88F, 1.50F),
        new(0.74F, 0.56F,  0.34F, 146F, 5.2F, 0.68F, 0.45F, 0.86F, 1.48F),
        new(0.94F, 0.68F,  0.36F, 150F, 4.8F, 0.82F, 0.45F, 0.85F, 1.48F),
        new(0.56F, 0.66F,  0.30F, 136F, 5.7F, 0.26F, 0.44F, 0.82F, 1.44F)
    ];

    internal static string AssetPath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "assets", "theme", name);

    internal static bool AssetsAvailable()
    {
        EnsureLoaded();
        return _nebula != null && _planet != null;
    }

    internal static bool LightAssetsAvailable()
    {
        EnsureLoaded();
        return _nebulaLight != null;
    }

    internal static void DrawNebulaLayer(Graphics graphics, RectangleF bounds, float opacity)
    {
        EnsureLoaded();
        if (_nebula != null) DrawCover(graphics, _nebula, bounds, opacity);
    }

    internal static void Render(Graphics graphics, RectangleF bounds, float dpiScale)
    {
        EnsureLoaded();
        var previousInterpolation = graphics.InterpolationMode;
        graphics.InterpolationMode = InterpolationMode.Bilinear;
        try
        {
            FillVertical(graphics, bounds, [Color.FromArgb(14, 12, 24), Canvas], [0F, 1F]);
            FillRadial(
                graphics,
                new RectangleF(bounds.Left + bounds.Width * 0.30F, bounds.Top - bounds.Height * 0.70F,
                    bounds.Width * 1.00F, bounds.Height * 1.15F),
                Color.FromArgb(74, 124, 58, 237));
            if (_nebula != null)
            {
                DrawCover(graphics, _nebula, bounds, 0.62F);
            }

            FillVertical(
                graphics,
                bounds,
                [Color.FromArgb(0, Canvas), Color.FromArgb(112, Canvas), Color.FromArgb(240, Canvas), Color.FromArgb(255, Canvas)],
                [0F, 0.36F, 0.80F, 1F]);
            using (var left = new LinearGradientBrush(
                       new RectangleF(bounds.Left - 1F, bounds.Top, bounds.Width * 0.44F + 2F, bounds.Height),
                       Color.FromArgb(176, Canvas),
                       Color.FromArgb(0, Canvas),
                       LinearGradientMode.Horizontal))
            {
                graphics.FillRectangle(left, bounds.Left, bounds.Top, bounds.Width * 0.44F, bounds.Height);
            }

            DrawStars(graphics, bounds, dpiScale);
            if (_planet != null)
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                DrawPlanet(graphics, _planet, bounds, dpiScale);
            }
        }
        finally
        {
            graphics.InterpolationMode = previousInterpolation;
        }
    }

    internal static void RenderLight(Graphics graphics, RectangleF bounds, float dpiScale)
    {
        EnsureLoaded();
        var previousInterpolation = graphics.InterpolationMode;
        graphics.InterpolationMode = InterpolationMode.Bilinear;
        try
        {
            FillVertical(
                graphics,
                bounds,
                [Color.FromArgb(194, 205, 248), Color.FromArgb(215, 210, 248), Color.FromArgb(234, 223, 248)],
                [0F, 0.52F, 1F]);
            if (_nebulaLight != null)
            {
                DrawDreamyLightScene(graphics, _nebulaLight, bounds);
            }

            FillVertical(
                graphics,
                bounds,
                [Color.FromArgb(0, CanvasLight), Color.FromArgb(0, CanvasLight), Color.FromArgb(36, 234, 224, 248), Color.FromArgb(68, 236, 226, 248)],
                [0F, 0.52F, 0.84F, 1F]);

            DrawDreamyLightSparkles(graphics, bounds, dpiScale);
        }
        finally
        {
            graphics.InterpolationMode = previousInterpolation;
        }
    }

    internal static void RenderAnimatedMeteors(
        Graphics graphics,
        RectangleF bounds,
        float dpiScale,
        float elapsedSeconds,
        bool lightMode,
        List<Rectangle> drawnBounds)
    {
        drawnBounds.Clear();
        if (bounds.Width <= 2F || bounds.Height <= 2F)
        {
            return;
        }

        var specs = lightMode ? LightAnimatedMeteors : DarkAnimatedMeteors;
        var angleRadians = (lightMode ? 32F : 34F) * MathF.PI / 180F;
        var dirTailX = MathF.Cos(angleRadians);
        var dirTailY = -MathF.Sin(angleRadians);
        var canvasBounds = Rectangle.FromLTRB(
            (int)MathF.Floor(bounds.Left),
            (int)MathF.Floor(bounds.Top),
            (int)MathF.Ceiling(bounds.Right),
            (int)MathF.Ceiling(bounds.Bottom));

        var prevSmoothing = graphics.SmoothingMode;
        var prevCompositing = graphics.CompositingMode;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        graphics.CompositingMode = CompositingMode.SourceOver;
        try
        {
            foreach (var spec in specs)
            {
                var cyclePhase = ((elapsedSeconds / spec.CycleSeconds) + spec.PhaseOffset) % 1F;
                if (cyclePhase < 0F)
                {
                    cyclePhase += 1F;
                }
                if (cyclePhase >= spec.ActiveDuty)
                {
                    continue;
                }

                var progress = cyclePhase / spec.ActiveDuty;
                var fadeIn = SmoothStep(0F, 0.14F, progress);
                var fadeOut = 1F - SmoothStep(0.70F, 1F, progress);
                var intensity = spec.PeakOpacity * fadeIn * fadeOut;
                if (intensity <= 0.025F)
                {
                    continue;
                }

                var travelPixels = spec.TravelWidthRatio * bounds.Width * progress;
                var head = new PointF(
                    bounds.Left + (spec.StartX * bounds.Width) - (dirTailX * travelPixels),
                    bounds.Top + (spec.StartY * bounds.Height) - (dirTailY * travelPixels));
                var tailLength = spec.TailLogicalLength * dpiScale * (0.72F + (0.28F * fadeIn));
                var tail = new PointF(
                    head.X + (dirTailX * tailLength),
                    head.Y + (dirTailY * tailLength));

                var glowRadius = (lightMode ? 4.0F : 4.8F) * dpiScale;
                var pad = (int)MathF.Ceiling(glowRadius + (4F * dpiScale));
                var dirty = Rectangle.FromLTRB(
                    (int)MathF.Floor(MathF.Min(head.X, tail.X)) - pad,
                    (int)MathF.Floor(MathF.Min(head.Y, tail.Y)) - pad,
                    (int)MathF.Ceiling(MathF.Max(head.X, tail.X)) + pad,
                    (int)MathF.Ceiling(MathF.Max(head.Y, tail.Y)) + pad);
                dirty = Rectangle.Intersect(canvasBounds, dirty);
                if (dirty.Width <= 0 || dirty.Height <= 0)
                {
                    continue;
                }

                var alpha = Math.Clamp((int)((lightMode ? 242 : 250) * intensity), 0, 255);
                if (alpha <= 2)
                {
                    continue;
                }

                var bloomTail = new PointF(
                    head.X + (dirTailX * (tailLength * 0.62F)),
                    head.Y + (dirTailY * (tailLength * 0.62F)));
                if (MathF.Abs(head.X - bloomTail.X) > 0.5F || MathF.Abs(head.Y - bloomTail.Y) > 0.5F)
                {
                    var bloomColor = lightMode
                        ? Color.FromArgb(alpha * 28 / 100, 248, 178, 218)
                        : Color.FromArgb(alpha * 28 / 100, 167, 139, 250);
                    using var bloomBrush = new LinearGradientBrush(
                        head,
                        bloomTail,
                        bloomColor,
                        Color.FromArgb(0, bloomColor));
                    using var bloomPen = new Pen(bloomBrush, Math.Max(2.4F, spec.LogicalWidth * 2.6F * dpiScale))
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round
                    };
                    graphics.DrawLine(bloomPen, head, bloomTail);
                }

                if (MathF.Abs(head.X - tail.X) > 0.5F || MathF.Abs(head.Y - tail.Y) > 0.5F)
                {
                    using var brush = new LinearGradientBrush(
                        head,
                        tail,
                        Color.FromArgb(alpha, 255, 252, 255),
                        Color.FromArgb(0, 167, 139, 250));
                    brush.InterpolationColors = lightMode
                        ? new ColorBlend
                        {
                            Colors =
                            [
                                Color.FromArgb(alpha, 255, 252, 238),
                                Color.FromArgb(alpha * 78 / 100, 248, 176, 218),
                                Color.FromArgb(alpha * 34 / 100, 167, 139, 250),
                                Color.FromArgb(0, 167, 139, 250)
                            ],
                            Positions = [0F, 0.22F, 0.60F, 1F]
                        }
                        : new ColorBlend
                        {
                            Colors =
                            [
                                Color.FromArgb(alpha, 254, 252, 255),
                                Color.FromArgb(alpha * 80 / 100, 221, 210, 255),
                                Color.FromArgb(alpha * 36 / 100, 167, 139, 250),
                                Color.FromArgb(0, 139, 92, 246)
                            ],
                            Positions = [0F, 0.20F, 0.58F, 1F]
                        };
                    using var pen = new Pen(brush, Math.Max(1.2F, spec.LogicalWidth * dpiScale))
                    {
                        StartCap = LineCap.Round,
                        EndCap = LineCap.Round
                    };
                    graphics.DrawLine(pen, head, tail);
                }

                var haloColor = lightMode
                    ? Color.FromArgb(alpha * 34 / 100, 255, 240, 198)
                    : Color.FromArgb(alpha * 38 / 100, 167, 139, 250);
                using (var glow = new SolidBrush(haloColor))
                {
                    graphics.FillEllipse(glow, head.X - glowRadius, head.Y - glowRadius, glowRadius * 2F, glowRadius * 2F);
                }

                var dot = (lightMode ? 1.50F : 1.62F) * dpiScale;
                var coreColor = lightMode
                    ? Color.FromArgb(alpha, 255, 253, 240)
                    : Color.FromArgb(alpha, 255, 253, 255);
                using (var core = new SolidBrush(coreColor))
                {
                    graphics.FillEllipse(core, head.X - dot, head.Y - dot, dot * 2F, dot * 2F);
                }

                drawnBounds.Add(dirty);
            }
        }
        finally
        {
            graphics.CompositingMode = prevCompositing;
            graphics.SmoothingMode = prevSmoothing;
        }
    }

    private static float SmoothStep(float edge0, float edge1, float value)
    {
        var t = Math.Clamp((value - edge0) / Math.Max(0.0001F, edge1 - edge0), 0F, 1F);
        return t * t * (3F - (2F * t));
    }

    private static void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        _nebula = TryLoad(NebulaAsset);
        _nebulaLight = TryLoad(NebulaLightAsset);
        _planet = TryLoad(PlanetAsset);
    }

    private static Bitmap? TryLoad(string name)
    {
        try
        {
            var path = AssetPath(name);
            if (File.Exists(path))
            {
                using var fileStream = File.OpenRead(path);
                using var fileImage = Image.FromStream(fileStream);
                return new Bitmap(fileImage);
            }

            using var embedded = typeof(AmethystThemeArtwork).Assembly
                .GetManifestResourceStream($"AmethystTheme.{name}");
            if (embedded == null)
            {
                return null;
            }

            using var resourceImage = Image.FromStream(embedded);
            return new Bitmap(resourceImage);
        }
        catch
        {
            return null;
        }
    }

    private static void FillVertical(Graphics graphics, RectangleF bounds, Color[] colors, float[] positions)
    {
        var area = new RectangleF(bounds.Left, bounds.Top - 1F, bounds.Width, bounds.Height + 2F);
        using var brush = new LinearGradientBrush(area, colors[0], colors[^1], LinearGradientMode.Vertical)
        {
            InterpolationColors = new ColorBlend { Colors = colors, Positions = positions }
        };
        graphics.FillRectangle(brush, bounds);
    }

    // Large, soft glows have no fine detail. Rasterize the gradient on a small
    // surface and stretch it, leaving stars, planet edges and text at native DPI.
    internal static void FillRadial(Graphics graphics, RectangleF ellipse, Color center, bool galaxy = false)
    {
        if (ellipse.Width <= 1F || ellipse.Height <= 1F)
        {
            return;
        }

        const int edge = 192;
        using var glow = new Bitmap(edge, edge, PixelFormat.Format32bppPArgb);
        using var path = new GraphicsPath();
        path.AddEllipse(0, 0, edge, edge);
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = center,
            SurroundColors = [Color.FromArgb(0, center)]
        };
        if (galaxy)
            brush.Blend = new Blend { Positions = [0, .45F, .8F, 1], Factors = [0, .12F, .55F, 1] };
        else
            brush.FocusScales = new PointF(.05F, .05F);
        using (var g = Graphics.FromImage(glow))
            g.FillPath(brush, path);
        graphics.DrawImage(glow, ellipse);
    }

    private static void DrawCover(Graphics graphics, Bitmap image, RectangleF bounds, float opacity)
    {
        var scale = Math.Max(bounds.Width / image.Width, bounds.Height / image.Height);
        var width = image.Width * scale;
        var height = image.Height * scale;
        var destination = new RectangleF(bounds.Right - width, bounds.Top, width, height);
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        graphics.DrawImage(
            image,
            [destination.Location, new PointF(destination.Right, destination.Top), new PointF(destination.Left, destination.Bottom)],
            new RectangleF(0F, 0F, image.Width, image.Height),
            GraphicsUnit.Pixel,
            attributes);
    }

    private static void DrawStars(Graphics graphics, RectangleF bounds, float dpiScale)
    {
        var random = new Random(0x7A51C0DE);
        var count = Math.Clamp((int)(bounds.Width * bounds.Height / 7200F), 90, 320);
        for (var i = 0; i < count; i++)
        {
            var x = bounds.Left + (float)random.NextDouble() * bounds.Width;
            var y = bounds.Top + MathF.Pow((float)random.NextDouble(), 1.35F) * bounds.Height;
            var size = (0.7F + (float)random.NextDouble() * 1.2F) * dpiScale;
            var alpha = 50 + random.Next(150);
            var tint = random.Next(3) switch
            {
                0 => Color.FromArgb(alpha, 237, 233, 254),
                1 => Color.FromArgb(alpha, 196, 181, 253),
                _ => Color.FromArgb(alpha, 246, 245, 255)
            };
            using var brush = new SolidBrush(tint);
            graphics.FillEllipse(brush, x - size / 2F, y - size / 2F, size, size);
        }

        for (var i = 0; i < 6; i++)
        {
            var x = bounds.Left + bounds.Width * (0.30F + (float)random.NextDouble() * 0.68F);
            var y = bounds.Top + bounds.Height * (float)random.NextDouble() * 0.55F;
            var arm = (2.6F + (float)random.NextDouble() * 2.4F) * dpiScale;
            using var glow = new SolidBrush(Color.FromArgb(34, 196, 181, 253));
            graphics.FillEllipse(glow, x - arm, y - arm, arm * 2F, arm * 2F);
            using var pen = new Pen(Color.FromArgb(150, 237, 233, 254), Math.Max(0.8F, dpiScale * 0.7F));
            graphics.DrawLine(pen, x - arm, y, x + arm, y);
            graphics.DrawLine(pen, x, y - arm, x, y + arm);
        }
    }

    private static void DrawPlanet(Graphics graphics, Bitmap planet, RectangleF bounds, float dpiScale)
    {
        var boxWidth = Math.Clamp(bounds.Width * 0.245F, 265F * dpiScale, 420F * dpiScale);
        var scale = boxWidth / PlanetBoxPixels;
        var boxHeight = boxWidth * 500F / 900F;
        var boxLeft = bounds.Left + bounds.Width * 0.51F - boxWidth / 2F;
        var boxTop = bounds.Top - boxHeight * 0.14F;
        var destination = new RectangleF(
            boxLeft - PlanetPaddingPixels * scale,
            boxTop - PlanetPaddingPixels * scale,
            planet.Width * scale,
            planet.Height * scale);
        graphics.DrawImage(planet, destination);
    }

    private static void DrawDreamyLightScene(Graphics graphics, Bitmap image, RectangleF bounds)
    {
        var scale = Math.Max(bounds.Width * 1.30F / image.Width, bounds.Height * 1.14F / image.Height);
        var width = image.Width * scale;
        var height = image.Height * scale;
        var desiredLeft = bounds.Left + bounds.Width * 0.50F - width * 0.71F;
        var left = Math.Min(bounds.Left, Math.Max(bounds.Right - width, desiredLeft));
        var desiredTop = bounds.Top - height * 0.12F;
        var top = Math.Min(bounds.Top, Math.Max(bounds.Bottom - height, desiredTop));
        var destination = new RectangleF(left, top, width, height);
        using var attributes = new ImageAttributes();
        attributes.SetWrapMode(WrapMode.TileFlipXY);
        graphics.DrawImage(
            image,
            [destination.Location, new PointF(destination.Right, destination.Top), new PointF(destination.Left, destination.Bottom)],
            new RectangleF(0F, 0F, image.Width, image.Height),
            GraphicsUnit.Pixel,
            attributes);
    }

    private static void DrawDreamyLightSparkles(Graphics graphics, RectangleF bounds, float dpiScale)
    {
        var prevSmoothing = graphics.SmoothingMode;
        graphics.SmoothingMode = SmoothingMode.AntiAlias;
        try
        {
            ReadOnlySpan<(float X, float Y, float Arm, bool Warm)> glints =
            [
                (0.24F, 0.14F, 3.2F, true),
                (0.46F, 0.11F, 2.8F, false),
                (0.88F, 0.16F, 3.4F, true),
                (0.32F, 0.48F, 2.6F, false),
                (0.76F, 0.62F, 2.8F, true),
                (0.54F, 0.76F, 2.4F, false)
            ];
            foreach (var glint in glints)
            {
                var x = bounds.Left + bounds.Width * glint.X;
                var y = bounds.Top + bounds.Height * glint.Y;
                var arm = glint.Arm * dpiScale;
                var glowColor = glint.Warm
                    ? Color.FromArgb(44, 255, 245, 200)
                    : Color.FromArgb(38, 249, 168, 212);
                using var glow = new SolidBrush(glowColor);
                graphics.FillEllipse(glow, x - arm * 1.4F, y - arm * 1.4F, arm * 2.8F, arm * 2.8F);
                using var pen = new Pen(Color.FromArgb(185, 255, 252, 240), Math.Max(0.85F, 0.8F * dpiScale));
                graphics.DrawLine(pen, x - arm, y, x + arm, y);
                graphics.DrawLine(pen, x, y - arm, x, y + arm);
            }
        }
        finally
        {
            graphics.SmoothingMode = prevSmoothing;
        }
    }
}
