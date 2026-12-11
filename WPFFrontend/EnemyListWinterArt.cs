using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WPFFrontend;

public sealed class EnemyListWinterArt : FrameworkElement
{
    private static readonly BitmapImage FirLeft = Load("fir-left");
    private static readonly BitmapImage FirRight = Load("fir-right");
    private static readonly BitmapImage FirA = Load("fir-a");
    private static readonly BitmapImage FirB = Load("fir-b");
    private static readonly BitmapSource Bow = BrightenRedVelvet(Load("velvet-bow"));
    private static readonly BitmapImage Lantern = Load("lantern");
    private static readonly BitmapImage Snowbank = Load("snowbank");
    private static readonly DrawingImage Crystal = CreateCrystal();
    private static readonly Flake[] Flakes = CreateFlakes();

    private readonly List<Point> bulbs = new();
    private readonly DispatcherTimer timer = new(DispatcherPriority.Render);
    private readonly Stopwatch clock = new();
    private DrawingGroup frame;
    private Size frameSize;

    public EnemyListWinterArt()
    {
        timer.Interval = TimeSpan.FromSeconds(1.0 / 24);
        timer.Tick += (_, _) => InvalidateVisual();
        Loaded += (_, _) => UpdateAnimation();
        Unloaded += (_, _) => StopAnimation();
        IsVisibleChanged += (_, _) => UpdateAnimation();
    }

    private void UpdateAnimation()
    {
        if (IsLoaded && IsVisible)
        {
            clock.Start();
            timer.Start();
        }
        else
        {
            StopAnimation();
        }
    }

    private void StopAnimation()
    {
        clock.Stop();
        timer.Stop();
    }

    private static BitmapImage Load(string name)
    {
        var bitmap = new BitmapImage(new Uri("pack://application:,,,/BG Radar Overlay;component/artwork/enemy-list-winter/" + name + ".png"));
        bitmap.Freeze();
        return bitmap;
    }

    private static BitmapSource BrightenRedVelvet(BitmapSource source)
    {
        var bitmap = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = bitmap.PixelWidth * 4;
        var pixels = new byte[stride * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, stride, 0);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            double red = pixels[i + 2] / 255.0;
            // The velvet has very little green compared with the gold piping.
            double velvet = Math.Clamp((pixels[i + 2] * 0.6 - pixels[i + 1]) / 28.0, 0, 1);
            double lift = 0.48 * red * (1 - red) * 255 * velvet;
            pixels[i + 2] += (byte)Math.Round(lift);
            pixels[i + 1] += (byte)Math.Round(lift * 0.31);
            pixels[i] = (byte)Math.Min(255, pixels[i] + Math.Round(lift * 0.18));
        }
        var result = BitmapSource.Create(bitmap.PixelWidth, bitmap.PixelHeight, source.DpiX, source.DpiY,
            PixelFormats.Bgra32, null, pixels, stride);
        result.Freeze();
        return result;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        if (frame == null || RenderSize != frameSize)
        {
            frameSize = RenderSize;
            frame = CreateFrame(frameSize.Width, frameSize.Height);
        }
        dc.DrawDrawing(frame);

        double seconds = clock.Elapsed.TotalSeconds;
        DrawIllumination(dc, seconds);
        double phase = seconds % 12 / 12;
        foreach (var flake in Flakes)
            flake.Draw(dc, frameSize, phase);

        double sparkle = (1 + Math.Cos(phase * 2 * Math.PI)) / 2;
        double radius = 2 + sparkle;
        var glint = new Point(ActualWidth * .14, 4);
        dc.PushOpacity(.27 + .71 * sparkle);
        dc.DrawLine(GlintPen, new Point(glint.X - radius, glint.Y), new Point(glint.X + radius, glint.Y));
        dc.DrawLine(GlintPen, new Point(glint.X, glint.Y - radius), new Point(glint.X, glint.Y + radius));
        dc.Pop();
    }

    private static readonly Pen GlintPen = new(Brushes.Azure, .8);

    private DrawingGroup CreateFrame(double width, double height)
    {
        bulbs.Clear();
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            WinterGarland.DrawSides(dc, bulbs, width, height, height - 40);

            // Only the plain fir repeats. On very narrow lists shrink the three anchors together.
            double scale = Math.Min(1, width / 160);
            double firScale = scale * 1.12;
            // Overlapping snow caps tuck behind the needles up to the top border.
            dc.DrawRectangle(Brushes.LightSteelBlue, null, new Rect(0, 0, width, 3 * scale));
            dc.PushTransform(new ScaleTransform(1, -1));
            for (double x = -24; x < width; x += 62)
                dc.DrawImage(Snowbank, new Rect(x, -8 * scale, 86, 10 * scale));
            dc.Pop();

            var left = new Rect(-1, -1, 48 * firScale, 40 * firScale);
            var right = new Rect(width - 55 * firScale + 1, -1, 55 * firScale, 40 * firScale);
            var bow = new Rect(width / 2 - 38 * scale, -2, 76 * scale, 48 * scale);
            // Map the painted bulb centers from sprite pixels to this list's current width.
            void HeaderBulb(Rect area, BitmapImage sprite, double px, double py, bool filler = false)
            {
                var bulb = new Point(area.X + px * area.Width / sprite.PixelWidth,
                                     area.Y + py * area.Height / sprite.PixelHeight);
                if (!bow.Contains(bulb) && !(filler && (left.Contains(bulb) || right.Contains(bulb))))
                    bulbs.Add(bulb);
            }
            int sprig = 0;
            for (double x = 26 * firScale; x < width - 30 * firScale; x += 36 * firScale)
            {
                bool alternate = sprig++ % 2 != 0;
                var sprite = alternate ? FirB : FirA;
                var area = new Rect(x, alternate ? 0 : -1, 48 * firScale, 40 * firScale);
                dc.DrawImage(sprite, area);
                HeaderBulb(area, sprite, alternate ? 107 : 53, alternate ? 114 : 71, true);
                HeaderBulb(area, sprite, alternate ? 194 : 155, 101, true);
            }
            dc.DrawImage(FirLeft, left);
            dc.DrawImage(FirRight, right);
            dc.DrawImage(Bow, bow);
            HeaderBulb(left, FirLeft, 234, 71);
            HeaderBulb(right, FirRight, 22, 97);
            HeaderBulb(right, FirRight, 94, 64);

            void Drift(double x, double span, double depth) =>
                dc.DrawImage(Snowbank, new Rect(x, height - depth + 1, span, depth));

            for (double x = -21; x < width; x += 58) Drift(x, 84, 8);
            Drift(-9, 80, 14);
            Drift(width - 96, 110, 14);
            dc.DrawImage(Lantern, new Rect(width - 39, height - 55, 39, 57));
            dc.PushTransform(new ScaleTransform(-1, 1, width - 19.5, 0));
            Drift(width - 52, 65, 21);
            dc.Pop();
        }
        group.Freeze();
        return group;
    }

    private void DrawIllumination(DrawingContext dc, double seconds)
    {
        static double Wave(double angle) => (1 + Math.Sin(angle)) / 2;
        double angle = seconds * Math.PI / 3;
        for (int i = 0; i < bulbs.Count; i++)
        {
            double level = WinterGarland.Brightness(angle, i);
            double radius = 4 + 5 * level;
            dc.PushOpacity(level);
            WinterGarland.DrawBulb(dc, bulbs[i], radius);
            dc.Pop();
        }
        double flame = .2 + .8 * (.52 * Wave(angle * 5) + .30 * Wave(angle * 9 + .9) + .18 * Wave(angle * 13));
        var wick = new Point(ActualWidth - 17.7, ActualHeight - 21.4);
        dc.PushOpacity(flame);
        dc.DrawEllipse(WinterGarland.AmberGlow, null, wick, 11 + 9 * flame, 13 + 11 * flame);
        dc.DrawEllipse(Brushes.Cornsilk, null, wick, 1.25, 1.8 + 1.6 * flame);
        dc.Pop();
    }

    private static DrawingImage CreateCrystal()
    {
        var arms = new StreamGeometry();
        using (var path = arms.Open())
        {
            for (int i = 0; i < 6; i++)
            {
                var rotation = new RotateTransform(i * 60);
                path.BeginFigure(new Point(), false, false);
                path.LineTo(rotation.Transform(new Point(0, -5)), true, false);
                path.BeginFigure(rotation.Transform(new Point(-1.6, -3.85)), false, false);
                path.LineTo(rotation.Transform(new Point(0, -2.5)), true, false);
                path.LineTo(rotation.Transform(new Point(1.6, -3.85)), true, false);
            }
        }
        var crystal = new DrawingGroup();
        using (var dc = crystal.Open())
        {
            var shadow = new SolidColorBrush(Color.FromArgb(106, 110, 151, 172));
            dc.DrawGeometry(null, new Pen(shadow, 1.8), arms);
            dc.DrawGeometry(null, new Pen(Brushes.Snow, 1.04), arms);
        }
        var image = new DrawingImage(crystal);
        image.Freeze();
        return image;
    }

    private static Flake[] CreateFlakes()
    {
        var random = new Random(237);
        const int slowCount = 13, fastCount = 5;
        var flakes = new Flake[slowCount + fastCount];
        for (int i = 0; i < flakes.Length; i++)
        {
            // Stagger each speed group independently so its spacing survives every wrap.
            bool fast = i >= slowCount;
            double y = fast ? (i - slowCount + .5) / fastCount : i / (double)slowCount;
            // A golden-ratio step spreads successive arrivals across the list.
            double x = (i * .61803398875 + random.NextDouble() * .08) % 1;
            double radius = i % 3 == 0 ? 4.7 + random.NextDouble() * 1.7 : 2 + random.NextDouble() * 2;
            flakes[i] = new Flake(i, x, y, radius, fast ? 2 : 1);
        }
        return flakes;
    }

    private readonly record struct Flake(int Index, double StartX, double StartY, double Radius, int Speed)
    {
        public void Draw(DrawingContext dc, Size size, double phase)
        {
            double progress = (StartY + phase * Speed) % 1;
            double sway = Math.Sin(phase * 2 * Math.PI + Index);
            double x = (StartX * size.Width + sway * 4 + 35 * (progress - .5)) % size.Width;
            if (x < 0) x += size.Width;
            double y = progress * (size.Height + 16) - 8;
            if (Index % 3 == 2)
            {
                dc.DrawEllipse(Brushes.FloralWhite, null, new Point(x, y), Radius * .55, Radius * .55);
                return;
            }
            dc.PushTransform(new RotateTransform(22 * sway + Index * 41, x, y));
            dc.DrawImage(Crystal, new Rect(x - Radius, y - Radius, 2 * Radius, 2 * Radius));
            dc.Pop();
        }
    }
}
