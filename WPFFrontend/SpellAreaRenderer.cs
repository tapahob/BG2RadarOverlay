using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BGOverlay;

namespace WPFFrontend;

internal sealed class SpellAreaRenderer(ResourceManager resources)
{
    private readonly SpriteArt art = new(resources);
    private readonly Dictionary<int, ActorOutline> sprites = new();
    private readonly record struct Pose(Rect Rect, Geometry Body, BitmapSource Outline, bool Affected);
    private List<Pose> poses = new(), previous = new();
    private (SpellArea Shape, Point Aim, Point Caster, Rect Camera, Rect View, SpellAreaStyle Style) last;
    private DrawingGroup shade, frame;
    private bool previousOutlines;
    private IReadOnlyList<Rect> clippedHud;
    private Rect clippedView;
    private Geometry worldClip;
    private static readonly Color Ink = Color.FromRgb(16, 12, 10);
    private static readonly SolidColorBrush excluded = new(Ink) { Opacity = .70 };

    internal void Draw(DrawingContext dc, AreaPreview area, Rect view)
    {
        var style = Configuration.AreaStyle;
        var key = (area.Shape, area.Aim, area.Caster, area.Camera, view, style);
        bool moved = key != last;
        if (moved)
        {
            var boundary = Boundary(area, view);
            shade = style == SpellAreaStyle.LightRim ? LightRim(area, view, boundary) : Feather(boundary, view);
            last = key;
        }
        poses.Clear();
        foreach (var (actor, hit) in area.Actors)
        {
            if (!sprites.TryGetValue(actor.Id, out var sprite))
                sprites[actor.Id] = sprite = new ActorOutline(art);
            var rect = sprite.Locate(actor, view.Size);
            if (rect.IsEmpty) continue;
            rect.Offset(view.Left, view.Top);
            if (!view.IntersectsWith(rect)) continue;
            poses.Add(new Pose(rect, sprite.Silhouette, sprite.Image, hit));
        }
        if (sprites.Count > area.Actors.Count)
        {
            var current = area.Actors.Select(t => t.Actor.Id).ToHashSet();
            foreach (int id in sprites.Keys.Where(id => !current.Contains(id)).ToArray()) sprites.Remove(id);
        }
        bool outlines = Configuration.OutlineSpellTargets;
        if (moved || previousOutlines != outlines || !poses.SequenceEqual(previous))
        {
            frame = Compose(view, outlines, style);
            (previous, poses) = (poses, previous);
            previousOutlines = outlines;
        }
        if (area.Hud is not { Count: > 0 } hud)
        {
            dc.DrawDrawing(frame);
            return;
        }
        if (clippedHud != hud || clippedView != view)
        {
            var panels = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var r in hud)
                panels.Children.Add(new RectangleGeometry(new Rect(view.X + r.X * view.Width,
                    view.Y + r.Y * view.Height, r.Width * view.Width, r.Height * view.Height)));
            worldClip = Geometry.Combine(new RectangleGeometry(view), panels, GeometryCombineMode.Exclude, null);
            worldClip.Freeze();
            clippedHud = hud;
            clippedView = view;
        }
        dc.PushClip(worldClip);
        dc.DrawDrawing(frame);
        dc.Pop();
    }

    private DrawingGroup Compose(Rect view, bool outlines, SpellAreaStyle style)
    {
        var silhouettes = new GeometryGroup { FillRule = FillRule.Nonzero };
        var unaffected = new GeometryGroup { FillRule = FillRule.Nonzero };
        var affected = new GeometryGroup { FillRule = FillRule.Nonzero };
        var edges = new DrawingGroup();
        using (var strokes = edges.Open())
        foreach (var (rect, body, outline, hit) in poses)
        {
            var transform = new MatrixTransform(rect.Width / outline.PixelWidth, 0, 0,
                rect.Height / outline.PixelHeight, rect.Left, rect.Top);
            var silhouette = new GeometryGroup { Transform = transform };
            silhouette.Children.Add(body);
            silhouettes.Children.Add(silhouette);
            (hit ? affected : unaffected).Children.Add(silhouette);
            if (hit && outlines) strokes.DrawImage(outline, rect);
        }

        // Transparent holes reveal the engine's already lit and equipped sprites.
        // Clip the red ink as well, so intersecting outlines cannot tint their neighbours.
        var result = new DrawingGroup();
        using (var dc = result.Open())
        {
            dc.PushClip(new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(view), silhouettes));
            dc.DrawDrawing(shade);
            dc.DrawDrawing(edges);
            dc.Pop();
            if (style == SpellAreaStyle.Penumbra && unaffected.Children.Count != 0)
                dc.DrawGeometry(excluded, null, new CombinedGeometry(GeometryCombineMode.Exclude, unaffected, affected));
        }
        result.Freeze();
        return result;
    }

    internal static Geometry Boundary(AreaPreview area, Rect view)
    {
        var shape = area.Shape;
        double sx = view.Width / area.Camera.Width, sy = view.Height / area.Camera.Height;
        Point Project(Point p) => new(view.Left + (p.X - area.Camera.Left) * sx,
            view.Top + (p.Y - area.Camera.Top) * sy);
        var aim = Project(area.Aim);
        var origin = Project(area.Caster);
        var axis = area.Aim - area.Caster;
        axis.Y /= .75;
        if (shape.Kind == SpellArea.Shape.Circle || shape.Kind == SpellArea.Shape.Cone && shape.Extent == 360)
            return new EllipseGeometry(shape.Kind == SpellArea.Shape.Circle ? aim : origin,
                shape.Radius * sx, shape.Radius * sy * .75);

        double facing = shape.Kind == SpellArea.Shape.Beam ? Math.Atan2(axis.Y, axis.X) : SpellArea.Facing(axis.X, axis.Y);
        Vector Offset(double angle, double distance) => new(Math.Cos(angle) * distance * sx, Math.Sin(angle) * distance * sy * .75);
        var path = new StreamGeometry();
        using var ctx = path.Open();
        if (shape.Kind == SpellArea.Shape.Cone)
        {
            double half = shape.Extent * Math.PI / 360;
            ctx.BeginFigure(origin, true, true);
            ctx.LineTo(origin + Offset(facing - half, shape.Radius), true, false);
            ctx.ArcTo(origin + Offset(facing + half, shape.Radius), new Size(shape.Radius * sx, shape.Radius * sy * .75),
                0, shape.Extent > 180, SweepDirection.Clockwise, true, false);
        }
        else
        {
            bool beam = shape.Kind == SpellArea.Shape.Beam;
            var side = Offset(facing + Math.PI / 2, beam ? SpellArea.BeamHalfWidth : shape.Radius);
            var end = beam ? aim : aim + Offset(facing, shape.Extent);
            var start = beam ? origin : aim - Offset(facing, shape.Extent);
            ctx.BeginFigure(start + side, true, true);
            ctx.LineTo(end + side, true, false);
            ctx.LineTo(end - side, true, false);
            ctx.LineTo(start - side, true, false);
        }
        return path;
    }

    private static DrawingGroup LightRim(AreaPreview area, Rect view, Geometry boundary)
    {
        var result = new DrawingGroup();
        using (var dc = result.Open())
        {
            dc.PushClip(boundary);
            if (boundary is EllipseGeometry)
            {
                var gradient = new RadialGradientBrush();
                gradient.GradientStops.Add(new GradientStop(Color.FromArgb(0, 249, 145, 39), .69));
                gradient.GradientStops.Add(new GradientStop(Color.FromArgb(120, 255, 172, 70), .94));
                gradient.GradientStops.Add(new GradientStop(Color.FromArgb(204, 255, 218, 145), 1));
                dc.DrawGeometry(gradient, null, boundary);
            }
            else
            {
                // Limit the inward glow by the spell's ground width so a narrow ray
                // retains a transparent core at every facing and camera zoom.
                double scale = Math.Min(view.Width / area.Camera.Width, .75 * view.Height / area.Camera.Height);
                double width = area.Shape.Kind switch
                {
                    SpellArea.Shape.Beam => SpellArea.BeamHalfWidth * .4,
                    SpellArea.Shape.Wall => Math.Min(area.Shape.Radius, area.Shape.Extent) * .4,
                    _ => area.Shape.Radius * Math.Min(.08, .35 * Math.Sin(Math.Min(180, area.Shape.Extent) * Math.PI / 360))
                };
                const int layers = 16;
                double previous = 0;
                for (int i = 0; i < layers; i++)
                {
                    double t = (i + 1.0) / layers;
                    double opacity = .72 * t * t;
                    var glow = new SolidColorBrush(Color.FromRgb(255, 180, 90)) { Opacity = (opacity - previous) / (1 - previous) };
                    var pen = new Pen(glow, 2 * width * scale * (layers - i) / layers) { LineJoin = PenLineJoin.Round };
                    dc.DrawGeometry(null, pen, boundary);
                    previous = opacity;
                }
            }
            dc.Pop();
            var edge = new Pen(new SolidColorBrush(Color.FromArgb(230, 255, 153, 67)), 1.2) { LineJoin = PenLineJoin.Round };
            dc.DrawGeometry(null, edge, boundary);
        }
        result.Freeze();
        return result;
    }

    internal static DrawingGroup Feather(Geometry boundary, Rect view)
    {
        var result = new DrawingGroup();
        var screen = new RectangleGeometry(view);
        const int steps = 12;
        double width = Math.Clamp(view.Height / 90, 4, 18);
        using (var dc = result.Open())
        {
            double previous = 0;
            for (int i = 0; i < steps; i++)
            {
                double t = (i + 1.0) / steps;
                double opacity = .70 * t * t * (3 - 2 * t);
                var brush = new SolidColorBrush(Ink) { Opacity = (opacity - previous) / (1 - previous) };
                Geometry clear = boundary;
                if (i > 0)
                {
                    var pen = new Pen(Brushes.Black, 2 * width * i / steps) { LineJoin = PenLineJoin.Round };
                    clear = Geometry.Combine(boundary, boundary.GetWidenedPathGeometry(pen), GeometryCombineMode.Union, null);
                }
                dc.DrawGeometry(brush, null, Geometry.Combine(screen, clear, GeometryCombineMode.Exclude, null));
                previous = opacity;
            }
        }
        result.Freeze();
        return result;
    }
}
