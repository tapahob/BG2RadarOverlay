using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WPFFrontend;

// Keeps the full footer registered to the card. Only the ink sitting on a
// painted corner needs clearance. Layout slots, scroll extents and input stay
// with their original controls.
internal sealed class WinterFooter : IDisposable
{
    private readonly WinterLayer layer;
    private readonly DrawingVisual picture;
    private readonly Grid card;
    private readonly ListView pockets;
    private readonly int imageWidth, imageHeight;
    private readonly record struct Edges(int Left, int Right);
    private static readonly Dictionary<BitmapSource, Edges[]> cache = new();
    private readonly Edges[] edges;
    private readonly Dictionary<FrameworkElement, TranslateTransform> offsets = new();
    private readonly List<Rect> crowded = new(), lastCrowded = new();
    private readonly List<Rect> placed = new();

    public WinterFooter(WinterLayer layer, BitmapSource image, DrawingVisual picture)
    {
        this.layer = layer;
        this.picture = picture;
        card = (Grid)layer.Parent;
        pockets = (ListView)card.FindName("pocketsListView");
        imageWidth = image.PixelWidth;
        imageHeight = image.PixelHeight;
        if (!cache.TryGetValue(image, out edges))
            cache[image] = edges = ReadEdges(image);
        layer.LayoutUpdated += Arrange;
        Arrange(null, EventArgs.Empty);
    }

    private static Edges[] ReadEdges(BitmapSource image)
    {
        var bitmap = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        int w = bitmap.PixelWidth, h = bitmap.PixelHeight;
        var pixels = new byte[w * h * 4];
        bitmap.CopyPixels(pixels, w * 4, 0);
        var result = new Edges[h];
        for (int y = 0; y < h; y++)
        {
            int left = 0, right = w;
            for (int x = 0; x < w; x++)
            {
                if (pixels[(y * w + x) * 4 + 3] < 170) continue;
                // Thin frost crossings in the middle are not opaque corner masses.
                if (x < w * .068) left = x + 1;
                if (x > w * .65) right = Math.Min(x, right);
            }
            result[y] = new Edges(left, right);
        }
        return result;
    }

    private void Arrange(object sender, EventArgs e)
    {
        placed.Clear();
        crowded.Clear();
        Move(card.FindName("Damage") as FrameworkElement);
        Move(card.FindName("SecondaryWeaponDamage") as FrameworkElement);
        Move(card.FindName("PocketsHeader") as FrameworkElement);
        for (int i = 0; i < pockets.Items.Count; i++)
            Move(pockets.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement);

        // A short or scrolled card may end on an arbitrary statistic or a long
        // wrapped description. Protect its ink locally if a corner lands there.
        if (card.FindName("CardScroll") is ScrollViewer scroll)
            InspectFixed(scroll, scroll.TranslatePoint(new Point(), layer).Y);

        if (lastCrowded.Count == crowded.Count)
        {
            bool same = true;
            for (int i = 0; i < crowded.Count; i++) same &= crowded[i] == lastCrowded[i];
            if (same) return;
        }
        lastCrowded.Clear();
        lastCrowded.AddRange(crowded);
        if (crowded.Count == 0) { picture.OpacityMask = null; return; }
        var coverage = VisualTreeHelper.GetContentBounds(picture);
        var cutouts = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var rect in crowded)
        {
            var local = rect;
            local.Offset(0, -picture.Offset.Y);
            cutouts.Children.Add(new RectangleGeometry(local, 3, 3));
        }
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.PushOpacity(.18);
            dc.DrawRectangle(Brushes.White, null, coverage);
            dc.Pop();
            dc.DrawGeometry(Brushes.White, null, new CombinedGeometry(GeometryCombineMode.Exclude,
                new RectangleGeometry(coverage), cutouts));
        }
        var mask = new DrawingBrush(drawing) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = coverage,
            ViewportUnits = BrushMappingMode.Absolute, Viewport = coverage };
        mask.Freeze();
        picture.OpacityMask = mask;
    }

    private void InspectFixed(DependencyObject node, double viewportTop)
    {
        if (node is FrameworkElement element)
        {
            if (!element.IsVisible || element.ActualHeight <= 0) return;
            var bounds = new Rect(element.TranslatePoint(new Point(), layer), element.RenderSize);
            if (bounds.Bottom < Math.Max(viewportTop, picture.Offset.Y) || bounds.Top >= layer.ActualHeight) return;
            if (element is TextBlock { Text.Length: > 0 } || element is Image { Source: not null })
            {
                Rect ink = InkBounds(element);
                if (!ink.IsEmpty && ink.Top >= viewportTop && OverlapsArt(ink)) crowded.Add(ink);
                return;
            }
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            InspectFixed(VisualTreeHelper.GetChild(node, i), viewportTop);
    }

    private Rect InkBounds(DependencyObject node)
    {
        if (node is not FrameworkElement el || !el.IsVisible) return Rect.Empty;
        if (el is TextBlock { Text.Length: > 0 } || el is Image { Source: not null })
        {
            double width = Math.Min(el.ActualWidth, Math.Max(0, el.DesiredSize.Width - el.Margin.Left - el.Margin.Right));
            return new Rect(el.TranslatePoint(new Point(0, el.ActualHeight * .11), layer),
                new Size(width, el.ActualHeight * .8));
        }
        Rect bounds = Rect.Empty;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(el); i++)
            bounds.Union(InkBounds(VisualTreeHelper.GetChild(el, i)));
        return bounds;
    }

    private (double Left, double Right) FreeSpan(Rect ink)
    {
        double scale = layer.ActualWidth / imageWidth;
        int first = Math.Clamp((int)Math.Floor((ink.Top - picture.Offset.Y) / scale), 0, imageHeight);
        int end = Math.Clamp((int)Math.Ceiling((ink.Bottom - picture.Offset.Y) / scale), 0, imageHeight);
        int left = 0, right = imageWidth;
        for (int y = first; y < end; y++)
        {
            left = Math.Max(left, edges[y].Left);
            right = Math.Min(right, edges[y].Right);
        }
        return (left * scale + 2, right * scale - 2);
    }

    private bool OverlapsArt(Rect ink)
    {
        var (left, right) = FreeSpan(ink);
        return ink.Left < left - .2 || ink.Right > right + .2;
    }

    private void Move(FrameworkElement element)
    {
        if (element?.IsVisible != true) return;
        var bounds = InkBounds(element);
        if (bounds.IsEmpty) return;
        offsets.TryGetValue(element, out var shift);
        bounds.Offset(-(shift?.X ?? 0), 0);
        var (left, right) = FreeSpan(bounds);
        foreach (var other in placed)
            if (bounds.Top < other.Bottom && bounds.Bottom > other.Top && other.Left <= bounds.Left)
                left = Math.Max(left, other.Right + 4);
        double x = right - left >= bounds.Width ? Math.Clamp(bounds.X, left, right - bounds.Width) - bounds.X : 0;
        if (shift == null && Math.Abs(x) > .05)
        {
            shift = new TranslateTransform();
            offsets[element] = shift;
            element.RenderTransform = shift;
            element.Unloaded += Forget;
        }
        if (shift != null && Math.Abs(shift.X - x) > .05) shift.X = x;
        bounds.Offset(x, 0);
        placed.Add(bounds);
    }

    private void Forget(object sender, RoutedEventArgs e)
    {
        var el = (FrameworkElement)sender;
        if (offsets.Remove(el, out var transform) && el.RenderTransform == transform)
            el.ClearValue(UIElement.RenderTransformProperty);
        el.Unloaded -= Forget;
    }

    public void Dispose()
    {
        layer.LayoutUpdated -= Arrange;
        foreach (var (element, transform) in offsets)
        {
            element.Unloaded -= Forget;
            if (element.RenderTransform == transform) element.ClearValue(UIElement.RenderTransformProperty);
        }
        offsets.Clear();
    }
}
