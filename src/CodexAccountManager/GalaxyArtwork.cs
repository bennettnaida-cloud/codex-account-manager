using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CodexAccountManager;

// Cache the sky once. Only the small, moving areas in the header are repainted.
internal static class GalaxyArtwork
{
    private static Color Ink(int rgb, int a = 255) => Color.FromArgb(a, Color.FromArgb(rgb));
    private static readonly (int Shadow, int Middle, int Light)[] Planets =
    [
        (0x190D45,0x8040D9,0xF7B1FF), (0x11103E,0x4B69E2,0x9AECFF),
        (0x351543,0xD45492,0xFFDAA3)
    ];

    private static void Glow(Graphics g, float x, float y, float rx, float ry, Color color)
    {
        using var path = new GraphicsPath();
        path.AddEllipse(x-rx, y-ry, rx*2, ry*2);
        using var brush = new PathGradientBrush(path)
        {
            CenterColor = color,
            SurroundColors = [Color.FromArgb(0, color)],
            Blend = new Blend { Positions = [0, .45F, .8F, 1], Factors = [0, .12F, .55F, 1] }
        };
        g.FillPath(brush, path);
    }

    private static void Spark(Graphics g, float x, float y, float r, Color color)
    {
        Glow(g,x,y,r*1.7F,r*1.7F,Color.FromArgb(color.A / 2, color));
        using var b = new SolidBrush(color);
        g.FillPolygon(b, new PointF[] {new(x,y-r),new(x+r*.15F,y-r*.16F),new(x+r*.82F,y),
            new(x+r*.15F,y+r*.16F),new(x,y+r),new(x-r*.15F,y+r*.16F),new(x-r*.82F,y),new(x-r*.15F,y-r*.16F)});
    }

    private static void Stars(Graphics g, float width, float height, int count, int seed)
    {
        var rng = new Random(seed);
        using var b = new SolidBrush(Color.White);
        for (int i = 0; i < count; i++)
        {
            float x = rng.NextSingle()*width, y = rng.NextSingle()*height;
            var magnitude = MathF.Pow(rng.NextSingle(), 4);
            float size = .48F + magnitude * 1.4F;
            var tint = (i%3) switch { 0 => 0xC4D6FF, 1 => 0xFFE2FF, _ => 0xE8C8FF };
            b.Color = Ink(tint, 68 + (int)(magnitude * 176));
            if (i%61 == 0) Spark(g, x, y, 2 + rng.NextSingle()*2.5F, Ink(tint, 222));
            else g.FillEllipse(b,x,y,size,size);
        }
    }

    // A single six-second loop. Vary each star's period and phase independently.
    private static readonly (float X, float Y, float Radius)[] Twinkles =
    [
        (.052F,.1F,3), (.214F,.82F,4), (.272F,.16F,3), (.354F,.48F,4),
        (.408F,.72F,5), (.43F,.15F,3), (.59F,.26F,5.5F), (.6F,.8F,3),
        (.677F,.57F,4), (.74F,.18F,4), (.835F,.89F,4.5F), (.927F,.12F,3.5F),
        (.977F,.75F,3)
    ];

    internal static void DrawMotion(Graphics g, Rectangle clip, float scale, float seconds, List<Rectangle> rects)
    {
        rects.Clear();
        if (clip.Width <= 0 || clip.Height <= 0) return;
        var state = g.Save();
        g.SetClip(clip, CombineMode.Intersect);
        g.CompositingMode = CompositingMode.SourceOver;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(scale, scale);
        float w = clip.Width / scale, h = clip.Height / scale;
        void Mark(float x1, float y1, float x2, float y2)
        {
            var area = Rectangle.Intersect(clip, Rectangle.FromLTRB(
                (int)MathF.Floor(x1 * scale) - 2, (int)MathF.Floor(y1 * scale) - 2,
                (int)MathF.Ceiling(x2 * scale) + 2, (int)MathF.Ceiling(y2 * scale) + 2));
            if (area.Width > 0 && area.Height > 0) rects.Add(area);
        }

        for (var i = 0; i < Twinkles.Length; ++i)
        {
            var (fx, fy, radius) = Twinkles[i];
            var brightness = .5F + .5F * MathF.Sin(seconds * MathF.Tau * (2 + i%3) / 6 + i*2.4F);
            var r = radius * (.42F + .68F * brightness);
            float x = w*fx, y = h*fy, margin = r*1.8F;
            Spark(g, x, y, r, Ink(i%2 == 0 ? 0xDAEEFF : 0xFFE0FF, 40 + (int)(215 * brightness)));
            Mark(x-margin, y-margin, x+margin, y+margin);
        }

        void Meteor(float start, float phase, float duration, float length, float span)
        {
            var t = (seconds + phase) % 6 / duration;
            if (t >= 1) return;
            var bright = length >= 80;
            var strength = Math.Min(1, Math.Min(t * 7, (1 - t) * 5)) * (bright ? 1 : .76F);
            var travel = Math.Min(w * span, 340);
            var drop = h + 8;
            var x = w * start - t * travel;
            var y = t * drop - 4;
            // Keep the strokes subdued behind the account summary on small windows.
            if (x < .405F * w)
            {
                var nearText = Math.Clamp((.405F * w - x) / 48, 0, 1);
                var inBand = Math.Clamp((y - 38) / 17, 0, 1);
                strength *= 1 - .75F * nearText * inBand;
            }
            // Match the taper to the flight direction even on a narrow window.
            var fraction = Math.Min(length / travel, .48F);
            var tail = new PointF(x + travel * fraction, y - drop * fraction);
            var head = Ink(bright ? 0xFCF9FF : 0xCEEBFF, (int)(255*strength));
            using var ray = new LinearGradientBrush(new PointF(x,y), tail, head, Ink(0xBA8AFF,0));
            using var pen = new Pen(ray, bright ? 1.35F : .95F);
            using var point = new SolidBrush(head);
            g.DrawLine(pen, x,y,tail.X,tail.Y);
            Glow(g,x,y,7,7,Ink(0xD9CBFF,(int)(209*strength)));
            g.FillEllipse(point, x-1.45F,y-1.45F,2.9F,2.9F);
            Mark(x-7, Math.Min(tail.Y-2,y-7), Math.Max(tail.X+2,x+7), y+7);
        }
        // Stagger two streams around the ringed planet. The shorter trails
        // are dimmer to keep the title and search field legible.
        Meteor(.462F, .32F, 1.88F,  94, .252F);
        Meteor(.743F, .81F, 2.04F, 104, .216F);
        Meteor(.508F, 1.25F, 1.74F, 68, .197F);
        Meteor(.881F, 1.79F, 2.14F, 72, .253F);
        Meteor(.422F, 2.37F, 1.69F, 80, .219F);
        Meteor(.793F, 2.84F, 1.93F, 95, .236F);
        Meteor(.478F, 3.26F, 2.09F, 110, .201F);
        Meteor(.707F, 3.88F, 1.61F, 59, .166F);
        Meteor(.395F, 4.33F, 1.82F, 62, .226F);
        Meteor(.816F, 4.77F, 2.12F, 119, .268F);
        Meteor(.494F, 5.41F, 1.93F, 90, .218F);
        Meteor(.732F, 5.85F, 1.78F, 65, .178F);
        g.Restore(state);
    }

    internal static void DrawSky(Graphics g, RectangleF bounds, float scale, ThemePalette palette)
    {
        var state = g.Save();
        g.Clear(palette.FormBackColor);
        g.InterpolationMode = InterpolationMode.Bilinear;
        AmethystThemeArtwork.DrawNebulaLayer(g,bounds,.58F);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.ScaleTransform(scale,scale);
        float w = bounds.Width / scale, h = bounds.Height / scale;
        using var fade = new LinearGradientBrush(new PointF(0,-1), new PointF(0,h+1),
            Ink(0x17082C,0), Ink(0x0F0D20,215));
        fade.Blend = new Blend { Positions = [0,.16F,.52F,1], Factors = [0,.27F,.74F,1] };
        g.FillRectangle(fade,0,0,w,h);
        float cx = w*.515F;
        AmethystThemeArtwork.FillRadial(g, new RectangleF(cx-w*.42F, -122, w*.84F, 320),
            Ink(0xAB4BFF,147), galaxy: true);
        AmethystThemeArtwork.FillRadial(g, new RectangleF(w*.38F, -h*.15F, w*.90F, h*1.14F),
            Ink(0x763FDB,84), galaxy: true);
        AmethystThemeArtwork.FillRadial(g, new RectangleF(-w*.36F, h*.45F, w*.80F, h*.92F),
            Ink(0x6949D3,88), galaxy: true);
        Stars(g,w,h,(int)Math.Clamp(w*h/660,100,2400),441);
        Stars(g,w,142,(int)w,812);
        using var shade = new LinearGradientBrush(new PointF(-1,0), new PointF(w+1,0),
            Ink(0x161029,195), Ink(0x161029,0));
        shade.Blend = new Blend { Positions = [0,.22F,.42F,1], Factors = [0,.17F,1,1] };
        g.FillRectangle(shade,0,0,w,h);
        if (w > 455)
        {
            DrawPlanet(g,cx+Math.Min(w*.15F,140),22,8,1,false,-18);
            DrawPlanet(g,cx-Math.Min(w*.166F,134),86,5,2,false,12);
            DrawPlanet(g,cx,54,Math.Min(w*.062F,40),0,true,-17);
        }
        g.Restore(state);
    }

    // Shade a sphere in local space. Latitude bands follow the spherical surface.
    private static Bitmap Sphere(int diameter, int variant)
    {
        var (shadow, mid, light) = Planets[variant%Planets.Length];
        var pixels = new int[diameter * diameter];
        static int Channel(int a, int b, int c, int shift, float intensity, float rim)
        {
            var start = (a >> shift) & 255;
            var middle = (b >> shift) & 255;
            var end = (c >> shift) & 255;
            var value = intensity < .5F ? start + (middle - start)*intensity*2
                : middle + (end - middle)*(intensity*2 - 1);
            return Math.Clamp((int)(value + rim*(255-value)),0,255);
        }
        for (int i=0; i<pixels.Length; i++)
        {
            float x = (i%diameter + .5F)*2/diameter - 1, y = (i/diameter + .5F)*2/diameter - 1;
            var radius = MathF.Sqrt(x*x + y*y);
            if (radius >= 1) continue;
            float z = MathF.Sqrt(1-radius*radius);
            var lat = y - .16F*z + .025F*MathF.Sin(x*5+y*3) + .009F*MathF.Cos(x*17+y*14);
            var band = .05F*MathF.Sin(lat*35) + .032F*MathF.Sin(lat*75) + .016F*MathF.Cos(lat*170);
            float diffuse = Math.Clamp(-.43F*x - .82F*y + .22F*z,0,1);
            float edge = MathF.Pow(radius,9);
            var tone = Math.Clamp(.035F + .85F*diffuse + .31F*edge + band*(.22F + diffuse),0,1);
            var rim = MathF.Pow(radius,35) * (.25F + diffuse*.72F);
            int Rgb(int shift) => Channel(shadow,mid,light,shift,tone,rim);
            int alpha = (int)Math.Min(255,(1-radius)*diameter*128);
            pixels[i] = alpha << 24 | Rgb(16) << 16 | Rgb(8) << 8 | Rgb(0);
        }
        var bitmap = new Bitmap(diameter,diameter,PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new Rectangle(0,0,diameter,diameter),ImageLockMode.WriteOnly,bitmap.PixelFormat);
        try { Marshal.Copy(pixels,0,data.Scan0,pixels.Length); }
        finally { bitmap.UnlockBits(data); }
        return bitmap;
    }

    private static void DrawPlanet(Graphics g, float x, float y, float r, int variant, bool ring, float tilt)
    {
        var state = g.Save();
        g.TranslateTransform(x,y);
        g.RotateTransform(tilt);
        Glow(g,0,-r*.4F,r*1.9F,r*1.55F,Ink(Planets[variant%Planets.Length].Light,212));
        void Rings(bool front)
        {
            using var gradient = new LinearGradientBrush(new PointF(-2.8F*r,0),new PointF(2.8F*r,0),Color.White,Color.White);
            gradient.InterpolationColors = new ColorBlend
            {
                Positions = [0,.24F,.6F,.83F,1],
                Colors = [Ink(0xC0AAFF,134),Ink(0xFFDEF9),Ink(0xA293FE,141),Ink(0xF7BBFF,220),Ink(0xBAA2FF,105)]
            };
            void Arc(float multiple, float weight)
            {
                var a = multiple*r;
                using var pen = new Pen(gradient,Math.Max(.44F,r*weight));
                g.DrawArc(pen,-a,-a*.19F,a*2,a*.38F,front?0:180,180);
            }
            Arc(1.82F,.075F);
            Arc(2.02F,.026F);
            if (r > 18)
            {
                Arc(1.61F,.014F);
                Arc(1.72F,.021F);
                Arc(1.93F,.011F);
                Arc(2.29F,.012F);
            }
        }
        if (ring) Rings(false);
        using var globe = Sphere(Math.Clamp((int)(r*5),32,256),variant);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(globe,-r,-r,r*2,r*2);
        if (ring) Rings(true);
        if (r>18)
        {
            Glow(g,-r*.46F,-r*.88F,19,11,Ink(0xFECCFF,185));
            Spark(g,-r*.46F,-r*.88F,4.5F,Color.White);
        }
        g.Restore(state);
    }

    internal static void DrawLogo(Graphics g, Rectangle box)
    {
        var state = g.Save();
        g.TranslateTransform(box.X,box.Y);
        g.ScaleTransform(box.Width/36F,box.Height/36F);
        using var path = UiDesign.CreateRoundedPath(new RectangleF(0,0,36,36),10F);
        using var fill = new LinearGradientBrush(new PointF(2,0),new PointF(26,35),Ink(0xA67AFF),Ink(0x5B2DC5));
        g.FillPath(fill,path);
        g.TranslateTransform(18,18);
        g.RotateTransform(-28);
        g.FillEllipse(Brushes.White,-8,-8,16,16);
        using var pen = new Pen(Color.White,1.65F);
        g.DrawEllipse(pen,-14,-3.4F,28,6.8F);
        using var orbit = new Pen(Ink(0x834EDB),1.6F);
        g.DrawArc(orbit,-14,-5.4F,28,6.8F,58,64);
        Spark(g,11,-5,3,Color.White);
        g.Restore(state);
    }
}
