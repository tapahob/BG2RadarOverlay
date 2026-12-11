using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BGOverlay;
using Bitmap = System.Drawing.Bitmap;
using static WinApiBindings.WinAPIBindings;

namespace WPFFrontend;

public sealed class MiniBuffLayer : FrameworkElement
{
    private const byte HostileCutoff = 200; // EVILCUTOFF in EA.IDS.
    private readonly ActorProjection projection = new();
    private readonly SpellLabelRenderer spellLabels = new();
    private readonly DrawingGroup frame = new();
    private sealed record BuffIcon(Rect Bounds, string Name, uint Expires);
    private sealed record Bar(DrawingGroup Drawing, BuffIcon[] Icons);
    private readonly ConditionalWeakTable<BGEntity, Bar> bars = new();
    private readonly ConditionalWeakTable<Bitmap, BitmapSource> icons = new();
    private readonly Dictionary<int, (string Name, Bitmap Icon)> castingSpells = new();
    private readonly Dictionary<int, (string Resref, uint GameTime)> peerCasts = new();
    private long nextSpellScan;
    private SpellAreaRenderer spellArea;
    internal void SetAreaArt(ResourceManager resources) => spellArea = new(resources);

    internal void ReceiveCast(int actor, string resref, uint gameTime)
    {
        if (resref.Length == 0) peerCasts.Remove(actor);
        else
        {
            // Bound stale entries if actors leave the area before their cast ends.
            if (peerCasts.Count >= 128 && !peerCasts.ContainsKey(actor))
                peerCasts.Remove(peerCasts.MinBy(entry => entry.Value.GameTime).Key);
            peerCasts[actor] = (resref, gameTime);
        }
        nextSpellScan = 0;
    }

    private readonly BitmapToImageSourceConverter converter = new();
    private readonly BitmapSource missingIcon = new BitmapImage(new Uri("pack://application:,,,/icons/not_found.png"));
    internal Drawing Frame => frame;
    internal bool IsIconHovered { get; private set; }
    internal bool IsSpellAreaShaded { get; private set; }

    internal void Paint(Rect viewport, IReadOnlyList<BGEntity> actors, bool showBuffs, bool showCasting, Point? pointer, double scale, SpellPreview spellPreview)
    {
        IsSpellAreaShaded = false;
        // Poll the simulation for spell changes separately from positioning the visible labels.
        long now = Environment.TickCount64;
        if (!showCasting)
        {
            castingSpells.Clear();
            nextSpellScan = 0;
        }
        else if (now >= nextSpellScan)
        {
            nextSpellScan = now + 32;
            castingSpells.Clear();
            foreach (var entity in actors)
            {
                if (Configuration.HideEnemyCastingSpells && entity.EnemyAlly >= HostileCutoff) continue;
                var sprite = entity.GetCurrentSpriteAddress();
                if (sprite == IntPtr.Zero) continue;
                var casting = entity.ReadCastingSpell(sprite);
                if (casting == null && peerCasts.TryGetValue(entity.Id, out var peer) &&
                    unchecked(entity.ReadGameTime() - peer.GameTime) <= 45)
                    casting = entity.ResolveCastingSpell(peer.Resref);
                if (casting is { } spell)
                    castingSpells[entity.Id] = spell;
            }
        }
        if (!showBuffs && castingSpells.Count == 0 && (spellPreview == null || !pointer.HasValue))
        {
            IsIconHovered = false;
            if (frame.Children.Count > 0) frame.Children.Clear();
            return;
        }
        // Keep the actor anchors, glyphs and pointer in a single coordinate space.
        var toCanvas = new ScaleTransform(scale, scale);
        viewport = toCanvas.Inverse.TransformBounds(viewport);
        if (pointer.HasValue) pointer = toCanvas.Inverse.Transform(pointer.Value);
        double textDpi = VisualTreeHelper.GetDpi(this).PixelsPerDip * scale;
        // The icon dimensions were authored at 70% on the scale slider.
        const double baseBuffScalePercent = 70;
        double buffScale = Configuration.MiniBuffScalePercent / baseBuffScalePercent;
        var buffTransform = new ScaleTransform(buffScale, buffScale);
        using var dc = frame.Open();
        dc.PushTransform(toCanvas);
        dc.PushClip(new RectangleGeometry(viewport));
        if (Configuration.ShowSpellArea && pointer.HasValue && spellPreview?.Area is { } area)
        {
            spellArea.Draw(dc, area, viewport);
            IsSpellAreaShaded = true;
        }
        BuffIcon hovered = null;
        BGEntity hoveredActor = null;
        foreach (var entity in actors)
        {
            bool casting = castingSpells.TryGetValue(entity.Id, out var spell);
            string saveLabel = null;
            if (pointer.HasValue) spellPreview?.Overhead?.TryGetValue(entity.Id, out saveLabel);
            bool showBar = showBuffs && (entity.EnemyAlly >= HostileCutoff
                || (Configuration.ShowPartyMiniBuffs && entity.EnemyAlly == 2));
            if (!showBar && !casting && saveLabel == null) continue;
            var actor = entity.GetCurrentSpriteAddress();
            if (!projection.TryLocate(actor, out int x, out int y, out int width, out int height)
                || x < 0 || x >= width || y < 0 || y >= height) continue;
            // CGameObject::m_canBeSeen tracks visibility from the party.
            if (ReadInt16(actor + 0x4C) <= 0 || (entity.EnemyAlly != 2 && ReadByte(actor + 0x3F73) != 0)) continue;

            // Each radar scan publishes fresh entity snapshots. Resolve their effects once,
            // while position and zoom continue to follow the current game frame.
            var bar = showBar ? bars.GetValue(entity, BuildBar) : null;
            if (bar?.Icons.Length == 0) bar = null;
            if (bar == null && !casting && saveLabel == null) continue;
            var animation = ReadPointer(actor + 0x3C40);
            int overhead = animation == IntPtr.Zero ? 0 : ReadInt32(animation + 0x1C);
            if (overhead <= 0) overhead = 44;
            double sx = viewport.Width / width, sy = viewport.Height / height;
            var origin = new Vector(viewport.Left + x * sx, viewport.Top + (y - overhead) * sy - 16);
            var bottom = origin.Y + (bar?.Drawing.Bounds.Top ?? 0) * buffScale;
            if (saveLabel != null)
                bottom = DrawCast(dc, viewport, saveLabel, null, origin.X, bottom, textDpi, forecast: true);
            if (casting)
            {
                // Buff rows grow upwards. Keep the spell above the top row.
                DrawCast(dc, viewport, spell.Name, spell.Icon, origin.X, bottom, textDpi);
            }
            if (bar == null) continue;
            dc.PushTransform(new TranslateTransform(origin.X, origin.Y));
            dc.PushTransform(buffTransform);
            dc.DrawDrawing(bar.Drawing);
            dc.Pop();
            dc.Pop();
            if (pointer is Point mouse)
            {
                var barPointer = new Point((mouse.X - origin.X) / buffScale, (mouse.Y - origin.Y) / buffScale);
                if (!bar.Drawing.Bounds.Contains(barPointer)) continue;
                foreach (var icon in bar.Icons)
                    if (icon.Bounds.Contains(barPointer))
                    {
                        // Later bars are drawn on top of earlier ones.
                        hovered = icon;
                        hoveredActor = entity;
                        break;
                    }
            }
        }
        IsIconHovered = hovered != null;
        if (hovered != null)
            DrawTooltip(dc, viewport, pointer.Value,
                BuffControl.TooltipText(hovered.Name, hovered.Expires, hoveredActor.ReadGameTime()),
                textDpi, 1, abovePointer: true);
        else if (spellPreview?.Tooltip != null && pointer.HasValue)
        {
            const double padding = 6;
            var label = spellLabels.Get(spellPreview.Tooltip, 14,
                Math.Clamp(viewport.Width - 2 * padding, 1, 300), int.MaxValue, textDpi);
            var bounds = TooltipBounds(viewport, pointer.Value, label.Width + 2 * padding,
                label.Height + 2 * padding, 1, abovePointer: true);
            label.Draw(dc, bounds.Left + padding, bounds.Top + padding);
        }
        dc.Pop();
        dc.Pop();
    }

    private Bar BuildBar(BGEntity entity)
    {
        try
        {
            entity.loadTimedEffects();
            var effects = entity.SpellProtection.Where(e => e.Expires == 0 || e.Expires >= entity.GameTime).ToArray();
            return ArrangeIcons(effects);
        }
        catch (Exception ex)
        {
            Logger.Error($"Could not read overhead buffs for actor {entity.Id}", ex);
            return new Bar(new DrawingGroup(), Array.Empty<BuffIcon>());
        }
    }

    private Bar ArrangeIcons((string Key, string Name, Bitmap Icon, uint Expires)[] effects)
    {
        const int columns = 5, size = 18, gap = 2;
        int rows = (effects.Length + columns - 1) / columns;
        var entries = new BuffIcon[effects.Length];
        var bar = new DrawingGroup();
        using (var dc = bar.Open())
        {
            for (int i = 0; i < effects.Length; i++)
            {
                int row = i / columns;
                int count = Math.Min(columns, effects.Length - row * columns);
                double left = -(count * (size + gap) - gap) / 2.0 + (i % columns) * (size + gap);
                double top = -(rows - row) * (size + gap) + gap;
                var bounds = new Rect(left, top, size, size);
                var (_, name, bitmap, expires) = effects[i];
                entries[i] = new BuffIcon(bounds, name, expires);
                var image = bitmap == null ? missingIcon : icons.GetValue(bitmap,
                    b => converter.BuffIcon(b, missingIcon));
                dc.DrawRoundedRectangle(Brushes.Wheat, null, bounds, 2, 2);
                DrawIcon(dc, image, left + 1, top + 1, size - 2);
            }
        }
        bar.Freeze();
        return new Bar(bar, entries);
    }

    private static readonly Typeface tooltipFont = new("Segoe UI");

    private static void DrawIcon(DrawingContext dc, BitmapSource image, double left, double top, double size)
    {
        double scale = size / Math.Max(image.PixelWidth, image.PixelHeight);
        double width = image.PixelWidth * scale, height = image.PixelHeight * scale;
        dc.DrawImage(image, new Rect(left + (size - width) / 2, top + (size - height) / 2, width, height));
    }

    private double DrawCast(DrawingContext dc, Rect viewport, string spell, Bitmap icon, double x, double bottom, double textDpi, bool forecast = false)
    {
        const double pad = 4, iconSize = 18, gap = 4;
        double iconSpace = icon == null ? 0 : iconSize + gap;
        var text = spellLabels.Get(spell, forecast ? 14 : 17,
            Math.Clamp(viewport.Width - 2 * pad - iconSpace, 1, 280), forecast ? int.MaxValue : 2, textDpi);
        double width = text.Width + 2 * pad + iconSpace;
        double height = Math.Max(text.Height, icon == null ? 0 : iconSize) + pad;
        double left = Math.Max(viewport.Left, Math.Min(x - width / 2, viewport.Right - width));
        double top = Math.Max(viewport.Top, bottom - height - 2);
        if (!forecast)
            dc.DrawRoundedRectangle(Brushes.Black, null, new Rect(left, top, width, height), 3, 3);
        if (icon != null)
        {
            var image = icons.GetValue(icon,
                b => (BitmapSource)converter.Convert(b, typeof(BitmapSource), null, null));
            DrawIcon(dc, image, left + pad, top + (height - iconSize) / 2, iconSize);
        }
        text.Draw(dc, left + pad + iconSpace, top + (height - text.Height) / 2);
        return top;
    }

    internal static void DrawTooltip(DrawingContext dc, Rect viewport, Point mouse, string content,
        double pixelsPerDip, double scale, bool abovePointer = false)
    {
        double padding = 6 * scale;
        var text = new FormattedText(content, CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight, tooltipFont, 13 * scale, Brushes.White, pixelsPerDip)
        {
            MaxTextWidth = Math.Clamp(viewport.Width - 2 * padding, 1, 300 * scale)
        };
        var bounds = TooltipBounds(viewport, mouse, text.Width + 2 * padding, text.Height + 2 * padding, scale, abovePointer);
        dc.DrawRoundedRectangle(Brushes.Black, null, bounds, 3 * scale, 3 * scale);
        dc.DrawText(text, new Point(bounds.Left + padding, bounds.Top + padding));
    }

    private static Rect TooltipBounds(Rect viewport, Point mouse, double width, double height, double scale, bool abovePointer)
    {
        double offset = 14 * scale;
        double left = Math.Max(viewport.Left, Math.Min(mouse.X + offset, viewport.Right - width));
        double top = mouse.Y + offset + height <= viewport.Bottom ? mouse.Y + offset
            : Math.Max(viewport.Top, mouse.Y - offset - height);
        if (abovePointer)
        {
            double above = mouse.Y - offset - height;
            if (above >= viewport.Top)
                top = above;
            else
                top = Math.Min(mouse.Y + 48 * scale, Math.Max(viewport.Top, viewport.Bottom - height));
        }
        return new Rect(left, top, width, height);
    }

    internal void Clear()
    {
        IsSpellAreaShaded = false;
        peerCasts.Clear();
        nextSpellScan = 0;
        castingSpells.Clear();
        IsIconHovered = false;
        if (frame.Children.Count > 0) frame.Children.Clear();
    }

    protected override void OnRender(DrawingContext dc) => dc.DrawDrawing(frame);
}
