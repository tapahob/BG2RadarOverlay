using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace WPFFrontend;

internal static class WinterGarland
{
    internal static readonly RadialGradientBrush AmberGlow = CreateAmberGlow();

    internal static void DrawSides(DrawingContext dc, List<Point> bulbs, double width, double leftEnd, double rightEnd)
    {
        DrawWire(dc, leftEnd);
        dc.PushTransform(new ScaleTransform(-1, 1, width / 2, 0));
        DrawWire(dc, rightEnd);
        dc.Pop();
        for (double y = 23; y < leftEnd - 2; y += 23) bulbs.Add(new Point(3.2, y));
        for (double y = 33; y < rightEnd - 2; y += 23) bulbs.Add(new Point(width - 3.2, y));
    }

    internal static double Brightness(double angle, int index)
    {
        static double Wave(double phase) => (1 + Math.Sin(phase)) / 2;
        return .15 + .85 * (.63 * Wave(angle * 3 + index * 1.99) + .37 * Wave(angle * 5 - index * .61));
    }

    internal static void DrawBulb(DrawingContext dc, Point center, double radius)
    {
        dc.DrawEllipse(AmberGlow, null, center, radius, radius);
        dc.DrawEllipse(Brushes.Cornsilk, null, center, 1.4, 1.8);
    }

    private static void DrawWire(DrawingContext dc, double end)
    {
        var wire = new StreamGeometry();
        using (var path = wire.Open())
        {
            path.BeginFigure(new Point(3, 3), false, false);
            path.BezierTo(new Point(-1, end * .29), new Point(7, end * .64), new Point(2, end), true, false);
        }
        var bronze = new SolidColorBrush(Color.FromArgb(235, 111, 75, 32));
        dc.DrawGeometry(null, new Pen(bronze, 1.25), wire);
    }

    private static RadialGradientBrush CreateAmberGlow()
    {
        var glow = new RadialGradientBrush();
        glow.GradientStops.Add(new GradientStop(Color.FromArgb(210, 255, 224, 145), 0));
        glow.GradientStops.Add(new GradientStop(Color.FromArgb(145, 255, 176, 51), .32));
        glow.GradientStops.Add(new GradientStop(Color.FromArgb(0, 255, 158, 43), 1));
        glow.Freeze();
        return glow;
    }

}
