using System;
using System.Buffers.Binary;
using BGOverlay;
using static BGOverlay.CREReader.CLASS;
using static WinApiBindings.WinAPIBindings;

namespace WPFFrontend;

// MXSPLPAL/RAN only describe memorization slots. In BG2EE the two adjustments
// are signed operands of GetPriestLevelCast. Locate each through the function's
// class dispatch, then read the live branch so in-place game patches are honored.
internal sealed class PriestCastingRules
{
    private int? paladin, ranger;

    internal void Read(ReadOnlySpan<byte> code, int codeRva, IntPtr module)
    {
        ReadOnlySpan<byte> dispatch = [0x48, 0x98, 0x44, 0x8B, 0x84, 0x81];
        ReadOnlySpan<byte> prologue = [0x0F, 0xB6, 0xC2, 0x48, 0x8B, 0xD9, 0xFF, 0xC8, 0x83, 0xF8, 0x14];
        int pos = code.IndexOf(prologue);
        while (pos >= 0 && pos + 34 <= code.Length)
        {
            int table = pos + 24;
            if (code.Slice(table, dispatch.Length).SequenceEqual(dispatch))
            {
                int tableRva = BinaryPrimitives.ReadInt32LittleEndian(code.Slice(table + dispatch.Length));
                paladin = ReadBranch(code, codeRva, tableRva, (int)PALADIN, module);
                ranger = ReadBranch(code, codeRva, tableRva, (int)RANGER, module);
                return;
            }
            int next = code[(pos + 1)..].IndexOf(prologue);
            if (next < 0) break;
            pos += next + 1;
        }
    }

    private static int? ReadBranch(ReadOnlySpan<byte> code, int rva, int table, int cls, IntPtr module)
    {
        long entry = (long)table - rva + (cls - 1) * 4;
        if (entry < 0 || entry > code.Length - 4) return null;
        int branch = BinaryPrimitives.ReadInt32LittleEndian(code.Slice((int)entry));
        if (branch < rva || branch - rva > code.Length - 32) return null;
        var prefix = new byte[27];
        if (!ReadInto(module + branch, prefix, prefix.Length) || prefix[0] != 0x83 || prefix[1] != 0x3D ||
            prefix[6] != 2 || prefix[25] != 0x75) return null;
        // The fallthrough is the Icewind Dale variant, the taken branch Baldur's Gate.
        if (ProcessHacker.gameName.Equals("icewind", StringComparison.OrdinalIgnoreCase)) return 0;
        int block = branch + 27 + (sbyte)prefix[26];
        if (block < rva || block - rva > code.Length - 28) return null;
        var bytes = new byte[28];
        ReadOnlySpan<byte> addLevel = [0x0F, 0xBF, 0x93, 0xD6, 0, 0, 0, 0x0F, 0xB6, 0, 0x83, 0xC0];
        return ReadInto(module + block, bytes, bytes.Length) && bytes.AsSpan(13, 12).SequenceEqual(addLevel)
            && bytes[26] == 3 && bytes[27] == 0xC2 ? (sbyte)bytes[25] : null;
    }

    internal int? Adjustment(CREReader.CLASS cls) => cls == PALADIN ? paladin : ranger;
}
