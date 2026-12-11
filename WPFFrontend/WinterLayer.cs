using BGOverlay;
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WPFFrontend;

public enum WinterPart { Card, Header, Divider }

// Siblings of the real content. A layer has no desired size, including when its
// retained visuals extend into the existing parchment margins.
public sealed class WinterLayer : FrameworkElement
{
    private readonly VisualCollection visuals;
    private static readonly Dictionary<string, BitmapSource> textures = new();
    private readonly List<Action<double, double>> motions = new();
    private readonly Random random = new(Random.Shared.Next());
    private readonly double phase = Random.Shared.NextDouble() * 6;
    public WinterPart Part { get; set; }
    // Inherited by all layers. The comparison harness uses the exact resting pose.
    public static readonly DependencyProperty MotionEnabledProperty = DependencyProperty.RegisterAttached(
        "MotionEnabled", typeof(bool), typeof(WinterLayer), new FrameworkPropertyMetadata(true,
        FrameworkPropertyMetadataOptions.Inherits, (d, _) => (d as WinterLayer)?.Rebuild()));
    public static void SetMotionEnabled(DependencyObject target, bool value) => target.SetValue(MotionEnabledProperty, value);
    public static bool GetMotionEnabled(DependencyObject target) => (bool)target.GetValue(MotionEnabledProperty);

    private bool ticking;
    private double elapsed;
    private readonly List<(Label Label, TranslateTransform Offset)> headerLabels = new();
    private WinterFooter footerLayout;
    private Window host;
    private long previousTick;
    private static readonly DispatcherTimer clock = new(DispatcherPriority.Render)
        { Interval = TimeSpan.FromSeconds(1.0 / 30) };
    private static int activeLayers;

    public WinterLayer()
    {
        visuals = new VisualCollection(this);
        IsHitTestVisible = false;
        Focusable = false;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        Loaded += (_, _) =>
        {
            Configuration.WinterDecorationChanged += ThemeChanged;
            host = Window.GetWindow(this);
            if (host != null) host.StateChanged += HostChanged;
            Rebuild();
        };
        Unloaded += (_, _) =>
        {
            Configuration.WinterDecorationChanged -= ThemeChanged;
            if (host != null) host.StateChanged -= HostChanged;
            host = null;
            Clear();
        };
        IsVisibleChanged += (_, _) => Rebuild();
        SizeChanged += (_, _) => Rebuild();
    }

    protected override int VisualChildrenCount => visuals.Count;
    protected override Visual GetVisualChild(int index) => visuals[index];

    private void HostChanged(object sender, EventArgs e) => Rebuild();
    private void ThemeChanged(object sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess()) Rebuild();
        else Dispatcher.InvokeAsync(Rebuild);
    }

    private void Clear()
    {
        if (ticking)
        {
            clock.Tick -= Tick;
            if (--activeLayers == 0) clock.Stop();
            ticking = false;
        }
        footerLayout?.Dispose();
        footerLayout = null;
        LayoutUpdated -= HeaderArranged;
        foreach (var (label, offset) in headerLabels)
            if (label.RenderTransform == offset) label.ClearValue(RenderTransformProperty);
        headerLabels.Clear();
        visuals.Clear();
        motions.Clear();
    }

    private void Rebuild()
    {
        Clear();
        if (!IsLoaded || !IsVisible || host?.WindowState == WindowState.Minimized ||
            Configuration.WinterDecoration == WinterTheme.Off || ActualWidth < 1 || ActualHeight < 1) return;
        switch (Part)
        {
            case WinterPart.Header:
                Header();
                if (Parent is Grid panel)
                {
                    foreach (var name in new[] { "EnemyName", "ClassesAndLevels", "Race", "Level" })
                    {
                        if (panel.FindName(name) is not Label label) continue;
                        var offset = new TranslateTransform();
                        label.RenderTransform = offset;
                        headerLabels.Add((label, offset));
                    }
                }
                LayoutUpdated += HeaderArranged;
                HeaderArranged(this, EventArgs.Empty);
                break;
            case WinterPart.Card:
                SideGarlands();
                var footer = Texture("Frost-footer");
                var footerVisual = Sprite("Frost-footer", 0, ActualHeight - footer.PixelHeight * Scale, ActualWidth);
                footerLayout = new WinterFooter(this, footer, footerVisual);
                if (GetMotionEnabled(this))
                {
                    SurfaceGlints(footerVisual, false);
                    Snow();
                }
                break;
            case WinterPart.Divider:
                if (int.TryParse(Tag as string, out int index))
                {
                    string name = "Frost-ink" + index;
                    double width = ActualWidth + 20;
                    double height = width * Aspect(name);
                    Sprite(name, -10, (ActualHeight - height) / 2, width);
                }
                break;
        }
        if (!GetMotionEnabled(this) || motions.Count == 0) return;
        previousTick = Environment.TickCount64;
        ticking = true;
        clock.Tick += Tick;
        if (++activeLayers == 1) clock.Start();
        Advance(0);
    }

    private void Tick(object sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        Advance(Math.Min(.1, (now - previousTick) / 1000.0));
        previousTick = now;
    }

    private void Advance(double dt)
    {
        elapsed += dt;
        foreach (var move in motions) move(elapsed + phase, dt);
    }

    private static BitmapSource Texture(string name)
    {
        if (textures.TryGetValue(name, out var texture)) return texture;
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = new Uri(ArtRoot + name + ".png");
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        textures.Add(name, image);
        return image;
    }

    private const string ArtRoot = "pack://application:,,,/BG Radar Overlay;component/artwork/winter/";
    private sealed record Registration(int Width, int HeaderHeight, int[][] Balls, int[][] HeaderLights, int[][] HeaderCrystals, int[][] FooterCrystals);
    private static Registration registration;
    private Registration Art
    {
        get
        {
            if (registration == null)
            {
                using var stream = Application.GetResourceStream(new Uri(ArtRoot + "registration.json")).Stream;
                registration = JsonSerializer.Deserialize<Registration>(stream,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            return registration;
        }
    }

    private static double Aspect(string name)
    {
        var image = Texture(name);
        return (double)image.PixelHeight / image.PixelWidth;
    }

    private DrawingVisual Sprite(string name, double x, double y, double width)
    {
        var image = Texture(name);
        var visual = new DrawingVisual { Offset = new Vector(x, y) };
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(image, new Rect(0, 0, width, width * Aspect(name)));
        }
        visuals.Add(visual);
        return visual;
    }

    private double Scale => Part == WinterPart.Header
        ? Math.Min(ActualWidth / Art.Width, ActualHeight / Art.HeaderHeight)
        : ActualWidth / Art.Width;
    private double HeaderLeft => (ActualWidth - Art.Width * Scale) / 2;

    private void Header()
    {
        var surface = Sprite("Frost-header", HeaderLeft, 0, Art.Width * Scale);
        double scale = Scale;
        var balls = Art.Balls;
        for (int i = 0; i < balls.Length; i++)
        {
            var placement = balls[i];
            double width = placement[2] * Scale;
            var body = Sprite("Frost-ball" + i, HeaderLeft + placement[0] * Scale, placement[1] * Scale, width);
            if (!GetMotionEnabled(this)) continue;
            var highlight = Sprite("Frost-glint" + i, body.Offset.X, body.Offset.Y, width);
            var swing = new RotateTransform(0, width * .5, 2 * Scale);
            var slide = new TranslateTransform();
            var transform = new TransformGroup();
            transform.Children.Add(slide);
            transform.Children.Add(swing);
            body.Transform = swing;
            highlight.Transform = transform;
            double offset = random.NextDouble() * Math.Tau;
            motions.Add((time, _) =>
            {
                double wave = Math.Sin(1.48 * time + offset);
                swing.Angle = 2.8 * wave;
                slide.X = scale * .95 * Math.Sin(time * 1.77 + offset);
                highlight.Opacity = .32 + .22 * wave;
            });
        }
        if (GetMotionEnabled(this))
        {
            SurfaceGlints(surface, true);
            HeaderLights();
        }
    }

    private static readonly Dictionary<(string, Int32Rect), BitmapSource> crops = new();

    private void HeaderLights()
    {
        foreach (var region in Art.HeaderLights)
        {
            var rect = new Int32Rect(region[0], region[1], region[2], region[2]);
            var low = Exposure("low", rect);
            var high = Exposure("high", rect);
            double offset = random.NextDouble() * Math.Tau;
            double speed = .9 + random.NextDouble() * 1.8;
            motions.Add((time, _) =>
            {
                double wave = Math.Sin(time * speed + offset);
                low.Opacity = Math.Max(0, -wave);
                high.Opacity = Math.Max(0, wave);
            });
        }

        DrawingVisual Exposure(string level, Int32Rect rect)
        {
            string key = "Frost-header-" + level;
            if (!crops.TryGetValue((key, rect), out var patch))
            {
                var image = new CroppedBitmap(Texture(key), rect);
                image.Freeze();
                crops[(key, rect)] = patch = image;
            }
            var sprite = new DrawingVisual();
            using (var dc = sprite.RenderOpen())
                dc.DrawImage(patch, new Rect(HeaderLeft + rect.X * Scale, rect.Y * Scale, rect.Width * Scale, rect.Height * Scale));
            visuals.Add(sprite);
            return sprite;
        }
    }

    private void HeaderArranged(object sender, EventArgs args)
    {
        if (headerLabels.Count != 4) return;
        double total = 0;
        for (int i = 0; i < 3; i++)
            total += InkHeight(headerLabels[i].Label);
        double gap = Math.Max(0, (ActualHeight - total) / 3);
        double cursor = 0;
        for (int i = 0; i < 4; i++)
        {
            var (label, offset) = headerLabels[i];
            double ink = InkHeight(label);
            double center = i < 3 ? cursor + ink / 2 + gap / 2 : 12 * Scale;
            var point = label.TranslatePoint(new Point(0, label.ActualHeight / 2), this);
            double next = offset.Y + center - point.Y;
            if (Math.Abs(offset.Y - next) > .05) offset.Y = next;
            cursor += ink + gap;
        }
    }

    private static double InkHeight(Label label)
    {
        double lineBox = label.ActualHeight - label.Padding.Top - label.Padding.Bottom;
        return Math.Max(1, lineBox - label.FontSize * .48);
    }

    private static readonly DrawingImage crystalFlash = MakeCrystalFlash();
    private static DrawingImage MakeCrystalFlash()
    {
        var glow = new RadialGradientBrush(Color.FromArgb(190, 255, 242, 195), Colors.Transparent);
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawEllipse(glow, null, new Point(8, 8), 7, 5);
            // Long, fine ray in a common light direction, with a much shorter cross-ray.
            dc.PushTransform(new RotateTransform(-22, 8, 8));
            dc.DrawGeometry(Brushes.Ivory, null, Geometry.Parse(
                "M0,8 L6.9,7.45 8,4.2 8.55,7.4 16,8 9.1,8.5 8,11.8 7.45,8.6 Z"));
            dc.Pop();
            dc.DrawEllipse(Brushes.White, null, new Point(8, 8), 1.15, 1.15);
        }
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    private void SurfaceGlints(DrawingVisual surface, bool header)
    {
        var sites = header ? Art.HeaderCrystals : Art.FooterCrystals;
        double scale = Scale;
        foreach (var site in sites)
        {
            var glint = new DrawingVisual();
            double width = (10 + 9 * random.NextDouble()) * scale;
            double height = width * crystalFlash.Height / crystalFlash.Width;
            using (var dc = glint.RenderOpen())
                dc.DrawImage(crystalFlash, new Rect(site[0] * scale - width / 2, site[1] * scale - height / 2, width, height));
            surface.Children.Add(glint);
            Flash(glint);
        }
    }

    private void Flash(DrawingVisual glint)
    {

        double duration = .28 + random.NextDouble() * .22;
        double age = duration - random.NextDouble() * (duration + 1.9);
        motions.Add((_, dt) =>
        {
            age += dt;
            if (age >= duration)
            {
                age = -.65 - random.NextDouble() * 2.4;
                duration = .28 + random.NextDouble() * .22;
            }
            double t = Math.Max(0, age / duration);
            glint.Opacity = t < .24 ? t / .24 : Math.Pow((1 - t) / .76, 1.6);
        });
    }

    private void SideGarlands()
    {
        var wire = new DrawingVisual();
        var bulbs = new List<Point>();
        using (var dc = wire.RenderOpen())
            WinterGarland.DrawSides(dc, bulbs, ActualWidth, Math.Max(3, ActualHeight - 4),
                Math.Max(3, ActualHeight - 12));
        visuals.Add(wire);

        // A handful of retained groups animate both edges without redrawing each bulb.
        const int phases = 12;
        for (int i = 0; i < Math.Min(phases, bulbs.Count); i++)
        {
            var lights = new DrawingVisual();
            using (var dc = lights.RenderOpen())
                for (int j = i; j < bulbs.Count; j += phases)
                    WinterGarland.DrawBulb(dc, bulbs[j], 8);
            lights.Opacity = WinterGarland.Brightness(phase, i);
            visuals.Add(lights);
            if (GetMotionEnabled(this))
            {
                int index = i;
                motions.Add((time, _) => lights.Opacity = WinterGarland.Brightness(time * Math.PI / 3, index));
            }
        }
    }

    private void Snow()
    {
        int count = Math.Clamp((int)(ActualWidth * ActualHeight / 4900), 5, 85);
        for (int i = 0; i < count; i++)
        {
            double size = 9 + 17 * Math.Pow(random.NextDouble(), 2);
            var sprite = Sprite("Frost-flake" + random.Next(3), 0, 0, size);
            var spin = new RotateTransform(0, size / 2, size / 2);
            sprite.Transform = spin;
            double x = random.NextDouble() * ActualWidth, y = random.NextDouble() * ActualHeight;
            double speed = 12 + size * .8 + random.NextDouble() * 14;
            double drift = 5 + random.NextDouble() * 11, frequency = .5 + random.NextDouble();
            double rotation = random.NextDouble() * 76 - 38, offset = random.NextDouble() * Math.Tau;
            double alpha = .86 + random.NextDouble() * .14;
            DrawingVisual flash = null;
            if (size >= 14 && i % 2 == 0)
            {
                flash = new DrawingVisual();
                using (var dc = flash.RenderOpen())
                    dc.DrawImage(crystalFlash, new Rect(size * .12, size * .29, size * .76, size * .42));
                visuals.Add(flash);
                Flash(flash);
            }
            motions.Add((time, dt) =>
            {
                y += speed * dt;
                if (y > ActualHeight)
                {
                    y = -size;
                    x = random.NextDouble() * ActualWidth;
                }
                sprite.Offset = new Vector(x + drift * Math.Sin(time * frequency + offset), y);
                spin.Angle = (time * rotation + offset * 40) % 360;
                sprite.Opacity = alpha * (.92 + .08 * Math.Sin(time * frequency * 1.4 + offset));
                if (flash != null) flash.Offset = sprite.Offset;
            });
        }
    }
}
