using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using BGOverlay;

namespace WPFFrontend;

internal sealed class SpellLabelRenderer
{
    private sealed record Style(string Family, FontWeight Weight, double Outline);

    private static readonly Dictionary<SpellFontStyle, Style> styles = new()
    {
        [SpellFontStyle.SilverEngraving] = new("Georgia", FontWeights.Bold, 2.1),
        [SpellFontStyle.LightBone] = new("Georgia", FontWeights.Normal, 2.1),
        [SpellFontStyle.WhiteStone] = new("Constantia", FontWeights.Bold, 2.1),
        [SpellFontStyle.FineSilver] = new("Cambria", FontWeights.Normal, 1.4)
    };

    // Sampled from the Normal row of CombatText/Art/ReferenceDigits.png.
    private static readonly Color highlight = Color.FromRgb(0xF4, 0xED, 0xDA);
    private static readonly Color midtone = Color.FromRgb(0xE7, 0xDA, 0xAD);
    private static readonly Color shade = Color.FromRgb(0xBB, 0xB3, 0x99);

    internal sealed record Label(double Width, double Height, Drawing Drawing)
    {
        internal void Draw(DrawingContext dc, double x, double y)
        {
            dc.PushTransform(new TranslateTransform(x, y));
            dc.DrawDrawing(Drawing);
            dc.Pop();
        }
    }

    private readonly record struct Key(string Text, SpellFontStyle Style, double FontSize,
        double MaxWidth, int MaxLines, double Dpi, CultureInfo Culture);
    private readonly Dictionary<Key, Label> cache = new();

    internal Label Get(string content, double size, double maxWidth, int maxLines, double dpi)
    {
        var key = new Key(content, Configuration.SpellLabelStyle, size, maxWidth, maxLines, dpi, CultureInfo.CurrentUICulture);
        if (cache.TryGetValue(key, out var label)) return label;

        var style = styles[key.Style];
        var typeface = new Typeface(new FontFamily(style.Family), FontStyles.Normal, style.Weight, FontStretches.Normal);
        var text = new FormattedText(content, key.Culture, FlowDirection.LeftToRight, typeface, size, Brushes.White, dpi)
        {
            MaxTextWidth = maxWidth,
            MaxLineCount = maxLines,
            Trimming = TextTrimming.CharacterEllipsis,
            LineHeight = Math.Ceiling(size * 1.35)
        };
        var glyphs = text.BuildGeometry(new Point());
        var edge = new SolidColorBrush(Color.FromRgb(0x31, 0x2A, 0x22));
        var pen = new Pen(edge, style.Outline) { LineJoin = PenLineJoin.Round };
        double inkTop = glyphs.Bounds.IsEmpty ? 0 : glyphs.Bounds.Top;
        // Repeat the bevel on each wrapped line, including multiline forecasts.
        var face = new LinearGradientBrush
        {
            MappingMode = BrushMappingMode.Absolute,
            StartPoint = new Point(0, inkTop),
            EndPoint = new Point(0, inkTop + text.LineHeight),
            SpreadMethod = GradientSpreadMethod.Repeat,
            GradientStops =
            {
                new GradientStop(highlight, 0),
                new GradientStop(midtone, 0.28),
                new GradientStop(shade, 0.65),
                new GradientStop(shade, 0.80),
                new GradientStop(highlight, 1)
            }
        };
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.PushTransform(new TranslateTransform(0, 1));
            dc.DrawGeometry(edge, pen, glyphs);
            dc.Pop();
            dc.DrawGeometry(null, pen, glyphs);
            dc.DrawGeometry(face, null, glyphs);
        }
        drawing.Freeze();
        label = new Label(text.Width, text.Height, drawing);
        if (cache.Count >= 128) cache.Clear();
        cache.Add(key, label);
        return label;
    }
}
