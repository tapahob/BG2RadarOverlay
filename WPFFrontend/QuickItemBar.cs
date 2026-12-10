using System;
using System.Diagnostics;
using static WinApiBindings.WinAPIBindings;

namespace WPFFrontend;

// Self-use items are consumed on click. Use the tooltip rectangle selected by the
// game's UI to identify their button before the click, including with a modded HUD.
internal sealed class QuickItemBar
{
    private IntPtr stack, count, tooltip, rect, width, height;
    private IntPtr bar, firstItem;
    private int barIndex = -1;
    private readonly IntPtr[] buttons = new IntPtr[12];
    private readonly byte[] bounds = new byte[16];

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

    internal int HoveredSlot(IntPtr game)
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
            (ReadInt32(bar + 0x58 + axis) switch
            {
                1 => screen - ReadInt32(bar + 0x60 + axis),
                2 => screen / 2 - ReadInt32(bar + 0x60 + axis) / 2,
                _ => 0
            });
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
