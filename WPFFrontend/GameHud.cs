using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Threading;
using System.Windows;
using static WinApiBindings.WinAPIBindings;

namespace WPFFrontend;

// The game's logical UI layout serves both spell-area clipping and quick-item picking.
internal sealed class GameHud(int pid) : IDisposable
{
    private IntPtr stack, count, tooltip, rect, width, height;
    private IntPtr bar, firstItem;
    private int barIndex = -1;
    private readonly IntPtr[] buttons = new IntPtr[12];
    private readonly byte[] bounds = new byte[16], variant = new byte[16];
    private readonly byte[] menuHeader = new byte[0x70], item = new byte[0x358];
    private readonly List<Rect> regions = new();
    private readonly HashSet<IntPtr> menus = new();
    private Rect[] lastRegions = [];
    private const int Capacity = 2048, RecordSize = 24;
    private readonly byte[] drawnItems = new byte[Capacity * RecordSize];
    private MemoryMappedViewAccessor drawnFrame;
    private long nextProbe;

    // Both tooltip picking and HUD clipping use the engine's logical UI coordinates.
    private static int Anchor(int alignment, int screen, int size) =>
        alignment switch { 1 => screen - size, 2 => screen / 2 - size / 2, _ => 0 };

    internal IReadOnlyList<Rect> OccupiedRegions()
    {
        if (width == IntPtr.Zero || height == IntPtr.Zero) return null;
        int w = ReadUInt16(width), h = ReadUInt16(height);
        if (w == 0 || h == 0) return null;
        regions.Clear();
        var screen = new Rect(0, 0, w, h);
        if (!ReadDrawnItems(screen) && !ReadMenuStack(screen)) return null;
        if (!regions.SequenceEqual(lastRegions)) lastRegions = regions.ToArray();
        return lastRegions;
    }

    // The native renderer reports the actual rectangles after the engine evaluates
    // each menu and widget, including per-instance Lua conditions in custom UIs.
    private bool ReadDrawnItems(Rect screen)
    {
        if (drawnFrame == null)
        {
            long now = Environment.TickCount64;
            if (now < nextProbe) return false;
            nextProbe = now + 2000;
            try
            {
                using var map = MemoryMappedFile.OpenExisting($@"Local\BG2Radar.Hud.1.{pid}", MemoryMappedFileRights.Read);
                drawnFrame = map.CreateViewAccessor(0, 8 + drawnItems.Length, MemoryMappedFileAccess.Read);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int seq = drawnFrame.ReadInt32(0);
            if (seq == 0 || (seq & 1) != 0) continue;
            Thread.MemoryBarrier();
            int n = drawnFrame.ReadInt32(4);
            if ((uint)n > Capacity) return false;
            if (n > 0) drawnFrame.ReadArray(8, drawnItems, 0, n * RecordSize);
            Thread.MemoryBarrier();
            if (drawnFrame.ReadInt32(0) != seq) continue;
            for (int j = 0; j < n * RecordSize; j += RecordSize)
            {
                var ptr = new IntPtr(BitConverter.ToInt64(drawnItems, j));
                if (ReadInto(ptr, item, item.Length) && HasVisual())
                    AddRegion(screen, drawnItems, j + 8, 0, 0);
            }
            return true;
        }
        return false;
    }

    // Older native modules and standalone Radar still have the live UI tree.
    // Include conditional controls conservatively when their last draw is unknown.
    private bool ReadMenuStack(Rect screen)
    {
        if (stack == IntPtr.Zero || count == IntPtr.Zero) return false;
        int n = ReadInt32(count);
        if (n is < 0 or > 256) return false;
        menus.Clear();
        for (int i = 0; i < n; i++)
        {
            var menu = ReadPointer(stack + i * 8);
            if (menu == IntPtr.Zero || !menus.Add(menu) || !ReadInto(menu, menuHeader, menuHeader.Length)) continue;
            int Origin(int axis, int screenSize) => BitConverter.ToInt32(menuHeader, 0x50 + axis) +
                Anchor(BitConverter.ToInt32(menuHeader, 0x58 + axis), screenSize, BitConverter.ToInt32(menuHeader, 0x60 + axis));
            int ox = Origin(0, (int)screen.Width), oy = Origin(4, (int)screen.Height);
            var ptr = new IntPtr(BitConverter.ToInt64(menuHeader, 0x28));
            // Use each item's current rectangle. The message log moves and resizes its
            // children inside a much larger menu when the player drags its handle.
            for (int j = 0; j < 2048 && ptr != IntPtr.Zero; j++)
            {
                if (!ReadInto(ptr, item, item.Length)) break;
                ptr = new IntPtr(BitConverter.ToInt64(item, 0x350));
                if (HasVisual()) AddRegion(screen, item, 0x40, ox, oy);
            }
        }
        return true;
    }

    private bool HasVisual()
    {
        // A label, button or drag handle can exist only to receive input. Its
        // area may span the whole screen. Only mask it if it also has content.
        bool Field(int offset) => BitConverter.ToInt64(item, offset) != 0;
        var alpha = new IntPtr(BitConverter.ToInt64(item, 0x70));
        if (alpha != IntPtr.Zero && ReadInto(alpha, variant, variant.Length) &&
            BitConverter.ToInt32(variant) == 0 && BitConverter.ToInt32(variant, 8) == 0) return false;
        int type = BitConverter.ToInt32(item);
        return type is 3 or 4 or 5 or 6 or 9 or 10 || // list, edit, movie, slider, slot, map
            Field(0x78) || Field(0x98) || Field(0xD8) || Field(0x110) || Field(0x118) || // fill, text, BAM, BMP
            Field(0x180) || Field(0x208) || // scrollbar, mosaic
            Field(0x248) || Field(0x250) || Field(0x258) || Field(0x288) || // portrait, paperdoll, meters, action bar
            Field(0x2A0) || Field(0x2E0); // progress bar, rectangle
    }

    private void AddRegion(Rect screen, byte[] source, int offset, int ox, int oy)
    {
        int w = BitConverter.ToInt32(source, offset + 8), h = BitConverter.ToInt32(source, offset + 12);
        if (w <= 0 || h <= 0) return;
        var r = new Rect((double)ox + BitConverter.ToInt32(source, offset),
            (double)oy + BitConverter.ToInt32(source, offset + 4), w, h);
        r.Intersect(screen);
        if (r.IsEmpty || r.Width <= 0 || r.Height <= 0) return;
        var unit = new Rect(r.X / screen.Width, r.Y / screen.Height, r.Width / screen.Width, r.Height / screen.Height);
        for (int i = 0; i < regions.Count; i++)
            if (regions[i].Contains(unit)) return;
        for (int i = regions.Count - 1; i >= 0; i--)
            if (unit.Contains(regions[i])) regions.RemoveAt(i);
        regions.Add(unit);
    }

    public void Dispose() => drawnFrame?.Dispose();

    internal void Locate(ReadOnlySpan<byte> code, int rva, ProcessModule module)
    {
        int menu = Unique(code, [0x85, 0xC9, 0x78, 0x17, 0x3B, 0x0D]);
        int tip = Unique(code, [0x33, 0xFF, 0x48, 0x85, 0xC0, 0x0F, 0x84, 0x91, 0, 0, 0, 0x40, 0x38, 0x38]);
        if (menu < 0 || menu + 26 > code.Length || tip < 7 || tip + 59 > code.Length ||
            !code.Slice(menu + 10, 8).SequenceEqual(new byte[] { 0x7D, 0x0F, 0x48, 0x63, 0xC1, 0x48, 0x8D, 0x0D }) ||
            !code.Slice(tip - 7, 3).SequenceEqual(new byte[] { 0x48, 0x8B, 5 }) ||
            !code.Slice(tip + 36, 3).SequenceEqual(new byte[] { 0x48, 0x8D, 0x15 })) return;
        count = Global(code, menu + 6, rva, module);
        stack = Global(code, menu + 18, rva, module);
        tooltip = Global(code, tip - 4, rva, module);
        width = Global(code, tip + 32, rva, module);
        rect = Global(code, tip + 39, rva, module);
        height = Global(code, tip + 55, rva, module);
    }

    private static int Unique(ReadOnlySpan<byte> code, ReadOnlySpan<byte> pattern)
    {
        int i = code.IndexOf(pattern);
        return i >= 0 && code[(i + 1)..].IndexOf(pattern) < 0 ? i : -1;
    }

    private static IntPtr Global(ReadOnlySpan<byte> code, int displacement, int rva, ProcessModule module)
    {
        long offset = (long)rva + displacement + 4 + BitConverter.ToInt32(code[displacement..]);
        return offset >= 0 && offset < module.ModuleMemorySize - 16 ? module.BaseAddress + (int)offset : IntPtr.Zero;
    }

    // Self-use items are consumed on click, so identify their button from the game's tooltip first.
    internal int HoveredQuickSlot(IntPtr game)
    {
        if (tooltip == IntPtr.Zero || rect == IntPtr.Zero || width == IntPtr.Zero || height == IntPtr.Zero ||
            stack == IntPtr.Zero || count == IntPtr.Zero || ReadByte(ReadPointer(tooltip)) == 0 ||
            !ReadInto(rect, bounds, bounds.Length)) return -1;
        int x = BitConverter.ToInt32(bounds), y = BitConverter.ToInt32(bounds, 4);
        int w = BitConverter.ToInt32(bounds, 8), h = BitConverter.ToInt32(bounds, 12);
        int n = ReadInt32(count);
        if (n is <= 0 or > 256 || w <= 0 || h <= 0) return -1;
        if (barIndex < 0 || barIndex >= n || ReadPointer(stack + barIndex * 8) != bar)
        {
            barIndex = -1;
            for (int i = n - 1; i >= 0; i--)
            {
                var menu = ReadPointer(stack + i * 8);
                if (menu == IntPtr.Zero || ReadString(ReadPointer(menu + 0x18), 16) != "WORLD_ACTIONBAR") continue;
                bar = menu;
                barIndex = i;
                break;
            }
            if (barIndex < 0) return -1;
            firstItem = IntPtr.Zero;
        }
        var first = ReadPointer(bar + 0x28);
        if (first == IntPtr.Zero) return -1;
        if (first != firstItem)
        {
            firstItem = first;
            Array.Clear(buttons);
            var item = first;
            for (int i = 0; i < 2048 && item != IntPtr.Zero; i++, item = ReadPointer(item + 0x350))
            {
                var action = ReadPointer(item + 0x288);
                if (action == IntPtr.Zero || ReadInt32(action) != 0) continue;
                int button = ReadInt32(action + 8);
                if ((uint)button < buttons.Length) buttons[button] = item;
            }
        }
        int origin(int axis, int screen) => ReadInt32(bar + 0x50 + axis) +
            Anchor(ReadInt32(bar + 0x58 + axis), screen, ReadInt32(bar + 0x60 + axis));
        x -= origin(0, ReadUInt16(width));
        y -= origin(4, ReadUInt16(height));
        var array = game + 0x4140;
        for (int i = 0; i < buttons.Length; i++)
        {
            int slot = ReadInt32(array + 0x1FB0 + i * 4) - 21;
            if ((uint)slot >= 3 || buttons[i] == IntPtr.Zero || !ReadInto(buttons[i] + 0x40, bounds, 16)) continue;
            if (BitConverter.ToInt32(bounds) == x && BitConverter.ToInt32(bounds, 4) == y &&
                BitConverter.ToInt32(bounds, 8) == w && BitConverter.ToInt32(bounds, 12) == h &&
                ReadInt32(array + i * 0x2A0) != 0 && ReadInt32(array + i * 0x2A0 + 0x29C) == 0) return slot;
        }
        return -1;
    }
}
