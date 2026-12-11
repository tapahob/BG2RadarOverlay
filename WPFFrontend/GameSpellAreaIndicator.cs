using System;
using System.Runtime.InteropServices;
using BGOverlay;
using static WinApiBindings.WinAPIBindings;

namespace WPFFrontend;

internal sealed class GameSpellAreaIndicator
{
    // CInfinity::RenderAOE tests the spell cursor, then the head of its drawing list.
    // Changing TEST RCX,RCX to XOR RCX,RCX takes the existing empty-list exit.
    // The list itself remains available to GameScreen, including for modded projectiles.
    private static readonly byte[] stock = [
        0x48, 0x8B, 0x88, 0x88, 0x10, 0, 0, 0x83, 0xB9, 0x58, 0x05, 0, 0, 0x14,
        0x0F, 0x85, 0x04, 0x04, 0, 0, 0x49, 0x8B, 0x8D, 0x88, 0x02, 0, 0,
        0x48, 0x85, 0xC9, 0x0F, 0x84, 0xF4, 0x03, 0, 0
    ];
    private const int Opcode = 28;
    private const byte Skip = 0x31;
    private readonly byte[] live = new byte[stock.Length];
    private readonly byte[] change = new byte[1];
    private readonly IntPtr process, address;
    private bool hidden;
    private long retryAt;

    internal GameSpellAreaIndicator(IntPtr process, IntPtr codeBase, ReadOnlySpan<byte> code)
    {
        this.process = process;
        int offset = code.IndexOf(stock);
        if (offset < 0 || code[(offset + 1)..].IndexOf(stock) >= 0) return;
        address = codeBase + offset;
        // A previous companion may have exited abruptly while an area was shaded.
        if (ReadGate() && live[Opcode] == Skip)
        {
            hidden = true;
            SetHidden(false);
        }
    }

    private bool ReadGate()
    {
        return ReadProcessMemory(process, address, live, live.Length, out var read) &&
            read == live.Length && live.AsSpan(0, Opcode).SequenceEqual(stock.AsSpan(0, Opcode)) &&
            live.AsSpan(Opcode + 1).SequenceEqual(stock.AsSpan(Opcode + 1));
    }

    internal void SetHidden(bool value)
    {
        if (address == IntPtr.Zero || hidden == value || Environment.TickCount64 < retryAt) return;
        change[0] = value ? Skip : stock[Opcode];
        if (ReadGate() && (live[Opcode] == stock[Opcode] || live[Opcode] == Skip) &&
            (live[Opcode] == change[0] || WriteProcessMemory(process, address + Opcode, change, 1, out var written) && written == 1))
        {
            FlushInstructionCache(process, address + Opcode, 1);
            hidden = value;
            return;
        }
        if (retryAt == 0) Logger.Info("Could not switch the game's spell area indicator.");
        retryAt = Environment.TickCount64 + 1000;
    }

    [DllImport("kernel32.dll")]
    private static extern bool FlushInstructionCache(IntPtr process, IntPtr address, nuint size);
}
