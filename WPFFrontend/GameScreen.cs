using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Windows;
using BGOverlay;
using static WinApiBindings.WinAPIBindings;

namespace WPFFrontend;

internal sealed record SpellPreview(string Tooltip, IReadOnlyDictionary<int, string> Overhead, AreaPreview Area = null);
internal sealed record AreaPreview(SpellArea Shape, Point Aim, Point Caster, Rect Camera,
    IReadOnlyList<(BGEntity Actor, bool Affected)> Actors, IReadOnlyList<Rect> Hud = null);

internal sealed class GameScreen : IDisposable
{
    internal GameSpellAreaIndicator SpellIndicator { get; }
    private readonly IntPtr chitinGlobal;
    private readonly PriestCastingRules priestRules = new();
    private readonly GameHud hud;
    private readonly byte[] ability = new byte[20];
    private readonly byte[] camera = new byte[0x28];
    private readonly byte[] point = new byte[8];
    private readonly byte[] indicator = new byte[24];

    private SpellArea ActiveAreaIndicator(IntPtr area)
    {
        var node = ReadPointer(area + 0x5C8 + 0x288);
        if (node == IntPtr.Zero) return null;
        var shape = ReadPointer(node + 16);
        if (shape == IntPtr.Zero || !ReadInto(shape, indicator, indicator.Length)) return null;
        int kind = BitConverter.ToInt32(indicator);
        if (kind == 0 && BitConverter.ToInt64(indicator, 4) != 0) return null; // single-target marker
        return SpellArea.FromGameIndicator(kind, BitConverter.ToInt32(indicator, 12), BitConverter.ToInt32(indicator, 16));
    }

    internal GameScreen(Process process)
    {
        hud = new GameHud(process.Id);
        try
        {
            var module = process.MainModule;
            using var file = File.OpenRead(module.FileName);
            using var image = new PEReader(file);
            var code = image.PEHeaders.SectionHeaders.First(s => s.Name == ".text");
            var bytes = image.GetSectionData(code.VirtualAddress).GetContent().AsSpan();
            SpellIndicator = new GameSpellAreaIndicator(Configuration.hProc, module.BaseAddress + code.VirtualAddress, bytes);
            priestRules.Read(bytes, code.VirtualAddress, module.BaseAddress);
            hud.Locate(bytes, code.VirtualAddress, module);

            // EEex's InfinityLoader.db locates g_pBaldurChitin from this instruction
            // sequence. Resolve the RIP-relative load once for this game build.
            ReadOnlySpan<byte> signature = [0x48, 0x89, 0x5C, 0x24, 0x30, 0x48, 0x8B, 0x5E, 0x10];
            int match = bytes.IndexOf(signature);
            const int displacement = 30;
            if (match < 0 || match + displacement + 4 > bytes.Length ||
                bytes[(match + signature.Length)..].IndexOf(signature) >= 0 ||
                !bytes.Slice(match + displacement - 3, 3).SequenceEqual(new byte[] { 0x48, 0x8B, 0x05 }))
                throw new InvalidDataException("Unrecognized g_pBaldurChitin reference.");

            int rva = code.VirtualAddress + match + displacement + 4 + BitConverter.ToInt32(bytes[(match + displacement)..]);
            if (rva >= 0 && rva <= module.ModuleMemorySize - IntPtr.Size)
                chitinGlobal = module.BaseAddress + rva;
        }
        catch (Exception ex)
        {
            Logger.Error("Could not locate the active game screen for casting labels", ex);
        }
    }

    public void Dispose() => hud.Dispose();

    internal IntPtr ActiveWorldGame()
    {
        if (chitinGlobal == IntPtr.Zero) return IntPtr.Zero;
        var chitin = ReadPointer(chitinGlobal);
        if (chitin == IntPtr.Zero) return IntPtr.Zero;
        var world = ReadPointer(chitin + 0x1110); // CBaldurChitin::m_pEngineWorld
        return world != IntPtr.Zero && ReadPointer(chitin + 0x208) == world
            ? ReadPointer(chitin + 0x1090) : IntPtr.Zero;
    }

    private bool ReadPoint(IntPtr address, out int x, out int y)
    {
        bool ok = ReadInto(address, point, point.Length);
        x = BitConverter.ToInt32(point, 0);
        y = BitConverter.ToInt32(point, 4);
        return ok;
    }

    private bool TryGetWorldCursor(IntPtr area, out int x, out int y)
    {
        x = y = 0;
        var chitin = ReadPointer(chitinGlobal);
        if (chitin == IntPtr.Zero) return false;
        var cursor = ReadPointer(chitin + 0x1088);
        if (cursor == IntPtr.Zero) return false;
        // The game swaps the spell cursor (20) for blocked ground (6) at obstacles.
        // Penumbra follows the pointer across both while spell targeting is active.
        int icon = ReadInt32(cursor + 0x558);
        bool shadeBlockedGround = icon == 6 && Configuration.ShowSpellArea && Configuration.AreaStyle == SpellAreaStyle.Penumbra;
        if (icon != 20 && !shadeBlockedGround) return false;
        if (!ReadPoint(chitin + 0xF98, out int mx, out int my) ||
            !ReadInto(area + 0x5C8 + 0x60, camera, camera.Length)) return false;
        int Field(int offset) => BitConverter.ToInt32(camera, offset - 0x60);
        int left = Field(0x68), top = Field(0x6C), right = Field(0x70), bottom = Field(0x74);
        if (mx < left || mx >= right || my < top || my >= bottom) return false;
        // Same viewport-to-world transform as CInfinity::RenderAOE, including zoom.
        x = Field(0x60) + (int)(((long)mx - left) * (Field(0x80) - Field(0x78)) / (right - left));
        y = Field(0x64) + (int)(((long)my - top) * (Field(0x84) - Field(0x7C)) / (bottom - top));
        return true;
    }

    internal SpellPreview SpellTargetPreview(IntPtr game, ProcessHacker scanner)
    {
        // ReadyCursor sets state 1 (point) or 2 (creature) and icon 20.
        // The last button remains populated after cancellation, so gate it first.
        if (game == IntPtr.Zero || scanner.ResourceManager == null) return null;
        int state = ReadInt16(game + 0x4030);
        bool aiming = state is 1 or 2 && ReadByte(game + 0x4038) == 20;
        int quick = !aiming && !Configuration.HideSpellForecast && state == 0 ? hud.HoveredQuickSlot(game) : -1;
        if (!aiming && quick < 0) return null;
        int visible = ReadByte(game + 0x6590);
        if (visible >= 12) return null;
        var area = ReadPointer(game + 0x6598 + visible * 8);
        if (area == IntPtr.Zero) return null;
        int picked = ReadInt32(area + 0x244);
        var head = ReadPointer(game + 0x66B0 + 8 + 8); // CAIGroup::m_memberList head
        if (head == IntPtr.Zero) return null;
        int selected = ReadInt32(head + 0x10);
        var actors = scanner.TargetingActors;
        var caster = actors.FirstOrDefault(e => e.Id == selected);
        var casterPtr = caster?.GetCurrentSpriteAddress() ?? IntPtr.Zero;
        if (casterPtr == IntPtr.Zero || ReadPointer(casterPtr + 0x18) != area) return null;
        var button = quick < 0 ? casterPtr + 0x4C30 : casterPtr + 0x3718 + 0x170 + quick * 52;
        if (!ReadInto(button + 0x1C, ability, ability.Length)) return null;

        int type = BitConverter.ToInt16(ability);
        if (type is < 0 or > 5 || quick >= 0 && type != 2) return null;
        var resources = scanner.ResourceManager;
        var targetPtr = actors.FirstOrDefault(e => e.Id == picked)?.GetCurrentSpriteAddress() ?? IntPtr.Zero;
        SpellForecast forecast;
        if (type == 2)
        {
            int slot = BitConverter.ToInt16(ability, 2), index = BitConverter.ToInt16(ability, 4);
            if (slot is < 0 or >= 39 || index < 0) return null;
            var item = ReadPointer(casterPtr + 0xFC0 + slot * 8);
            if (item == IntPtr.Zero) return null;
            string name = ReadString(item + 0x10, 8);
            if (!ValidName(name)) return null;
            var use = resources.ItemUseAbility(name, index);
            if (use == null || quick >= 0 && use.TargetType != 5) return null;
            forecast = SpellForecast.FromItem(use, casterPtr, targetPtr, game, priestRules, resources);
            if (quick >= 0)
            {
                var self = forecast?.Label(casterPtr, true);
                return self == null ? null : new SpellPreview(null, new Dictionary<int, string> { [selected] = self });
            }
        }
        else
        {
            string name = Encoding.ASCII.GetString(ability, 6, 8).TrimEnd('\0');
            if (!ValidName(name)) return null;
            forecast = SpellForecast.Create(resources.GetSPLReader(name + ".SPL"), casterPtr, game, priestRules, resources);
        }
        if (forecast == null) return null;
        var footprint = forecast.Ability.Projectile.Area ??
            (ReadInt32(game + 0x7DD8) != 0 ? ActiveAreaIndicator(area) : null);
        if (footprint != null)
        {
            if (!TryGetWorldCursor(area, out int mx, out int my) ||
                !ReadPoint(casterPtr + 0xC, out int cx, out int cy)) return null;
            // A creature-targeted ray ends at the picked sprite's ground position,
            // even when the pointer is over its head or weapon.
            if (state == 2 && targetPtr != IntPtr.Zero && ReadPointer(targetPtr + 0x18) == area &&
                ReadPoint(targetPtr + 0xC, out int tx, out int ty))
            {
                mx = tx;
                my = ty;
            }
            if (footprint.Kind != SpellArea.Shape.Circle && cx == mx && cy == my) return null;
            int width = BitConverter.ToInt32(camera, 0x20) - BitConverter.ToInt32(camera, 0x18);
            int height = BitConverter.ToInt32(camera, 0x24) - BitConverter.ToInt32(camera, 0x1C);
            if (width <= 0 || height <= 0 || !ReadPoint(area + 0x5C8 + 0xC0, out int left, out int top)) return null;
            var labels = new Dictionary<int, string>();
            var targets = new List<(BGEntity, bool)>();
            byte casterEA = ReadByte(casterPtr + 0x38);
            foreach (var actor in actors)
            {
                var ptr = actor.GetCurrentSpriteAddress();
                if (ptr == IntPtr.Zero || ReadPointer(ptr + 0x18) != area ||
                    !ReadPoint(ptr + 0xC, out int x, out int y) ||
                    !footprint.Contains(mx, my, cx, cy, x, y, actor.Id == selected)) continue;
                byte ea = ReadByte(ptr + 0x38);
                if (ReadInt16(ptr + 0x4C) <= 0 || (ea != 2 && ReadByte(ptr + 0x3F73) != 0)) continue;
                bool affected = forecast.Ability.Projectile.AcceptsAllegiance(casterEA, ea);
                targets.Add((actor, affected));
                if (!affected || Configuration.HideSpellForecast) continue;
                string label = forecast.Label(ptr, primary: actor.Id == picked);
                if (label != null) labels[actor.Id] = label;
            }
            var panels = Configuration.ShowSpellArea ? hud.OccupiedRegions() : null;
            var preview = panels != null ? new AreaPreview(footprint, new Point(mx, my),
                new Point(cx, cy), new Rect(left, top, width, height), targets, panels) : null;
            return labels.Count == 0 && preview == null ? null : new SpellPreview(null, labels, preview);
        }
        if (Configuration.HideSpellForecast || targetPtr == IntPtr.Zero || ReadPointer(targetPtr + 0x18) != area) return null;
        var result = forecast.Label(targetPtr, primary: true);
        return result == null ? null : new SpellPreview(result, null);
    }

    private static bool ValidName(string name) => name.Length > 0 && name.All(c => c >= 33 && c <= 126)
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}
