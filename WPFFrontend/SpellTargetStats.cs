using System;
using System.Collections.Generic;
using System.Text;
using BGOverlay;
using static WinApiBindings.WinAPIBindings;
using Class = BGOverlay.CREReader.CLASS;

namespace WPFFrontend;

internal sealed class SpellTargetStats
{
    private readonly byte[] data = new byte[0x978];
    private readonly byte[] ids = new byte[16];
    private readonly Dictionary<int, IntPtr[]> lists = new();
    private readonly Dictionary<IntPtr, byte[]> protections = new();
    internal readonly IntPtr Sprite;
    internal readonly int Kit, Images, CurrentHP, Id;
    private SpellTargetStats(IntPtr sprite)
    {
        Sprite = sprite;
        Kit = ReadUInt16(sprite + 0x79E) | ReadUInt16(sprite + 0x79C) << 16;
        Images = ReadByte(sprite + 0x3F71);
        CurrentHP = ReadInt16(sprite + 0x57C);
        Id = ReadInt32(sprite + 0x48);
    }

    internal static SpellTargetStats Read(IntPtr sprite)
    {
        var stats = new SpellTargetStats(sprite);
        var addr = sprite + (ReadInt32(sprite + 0x4EA4) == 0 ? 0x1DC8 : 0x1120);
        return ReadInto(addr, stats.data, stats.data.Length) && ReadInto(sprite + 0x38, stats.ids, stats.ids.Length)
            ? stats : null;
    }

    internal int Short(int offset) => BitConverter.ToInt16(data, offset);
    // IsProtectedFromSpell checks EVASION in the main derived stats and stun in the active set.
    internal bool CanEvade => (Int(0) & 0x20) == 0 && (ReadInt32(Sprite + 0x1120 + 0xC88 + 7 * 4) & (1 << 28)) != 0;
    internal int Int(int offset) => BitConverter.ToInt32(data, offset);
    internal Class ClassId => (Class)ids[3];
    internal byte Allegiance => ids[0];
    internal int? Identity(int file) => file switch
    {
        >= 2 and <= 5 => ids[file - 2], 6 => ids[13],
        7 => ids[14], 8 => ids[15], 9 => Kit, _ => null
    };

    internal int? RuleStat(int stat) => stat switch
    {
        0 => CurrentHP,
        >= 0x10A and <= 0x110 => Identity(stat - 0x10A + 2),
        >= 9 and <= 24 => Short(0x14 + 2 * (stat - 9)),
        >= 89 and <= 109 => Int(0xF8 + 4 * (stat - 89)),
        34 => Short(0x46), 73 => Short(0xBE), 74 => Short(0xC0), _ => null
    };

    internal int ClassCount => ClassId switch
    {
        Class.FIGHTER_MAGE_THIEF or Class.FIGHTER_MAGE_CLERIC => 3,
        Class.FIGHTER_MAGE or Class.FIGHTER_CLERIC or Class.FIGHTER_THIEF or Class.MAGE_THIEF or
        Class.CLERIC_MAGE or Class.CLERIC_THIEF or Class.FIGHTER_DRUID or Class.CLERIC_RANGER => 2,
        _ => 1
    };
    internal int MaxLevel => Math.Max(Short(0x46), Math.Max(ClassCount >= 2 ? Short(0x48) : 0,
                                                            ClassCount == 3 ? Short(0x4A) : 0));

    private IntPtr[] List(int offset)
    {
        if (lists.TryGetValue(offset, out var result)) return result;
        int count = Int(offset + 24);
        if (count == 0) return Array.Empty<IntPtr>();
        if (count is < 0 or > 2048) throw new InvalidOperationException();
        var node = new IntPtr(BitConverter.ToInt64(data, offset + 8));
        var buffer = new byte[24];
        result = new IntPtr[count];
        for (int i = 0; i < count; i++)
        {
            if (node == IntPtr.Zero || !ReadInto(node, buffer, buffer.Length)) throw new InvalidOperationException();
            result[i] = new IntPtr(BitConverter.ToInt64(buffer, 16));
            node = new IntPtr(BitConverter.ToInt64(buffer, 0));
        }
        return lists[offset] = result;
    }

    private bool NumberOnList(int offset, int number) => Array.IndexOf(List(offset), new IntPtr(number)) >= 0;
    private bool StoredNumberOnList(int offset, int number) =>
        Array.Exists(List(offset), ptr => ReadInt32(ptr) == number);
    private bool SpellOnList(int offset, string name) =>
        Array.Exists(List(offset), ptr => string.Equals(ReadString(ptr, 8), name, StringComparison.OrdinalIgnoreCase));

    private bool OpcodeBlocked(int offset, int op, int p1, int p2, string resource)
    {
        foreach (var address in List(offset))
        {
            if (!protections.TryGetValue(address, out var bytes))
            {
                bytes = new byte[0x130];
                if (!ReadInto(address, bytes, bytes.Length)) throw new InvalidOperationException();
                protections[address] = bytes;
            }
            int Field(int p) => BitConverter.ToInt32(bytes, p);
            if (Field(0x10) != op) continue;
            if (Field(0x120) != 0 || Field(0x124) != 0 && Field(0x20) == p2 ||
                Field(0x128) != 0 && Field(0x1C) == p1 || Field(0x12C) != 0 &&
                Encoding.ASCII.GetString(bytes, 0x30, 8).TrimEnd('\0').Equals(resource, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    internal bool ImmuneTo(int op, int p1, int p2) => OpcodeBlocked(0x328, op, p1, p2, "");

    internal bool Blocked(SpellEffect e, SpellAbility spell, int projectile, bool explosion, bool self)
    {
        int school = e.School ?? spell.School, secondary = e.SecondaryType ?? spell.SecondaryType;
        if (SpellOnList(0x760, spell.ResRef) || OpcodeBlocked(0x328, e.Op, e.P1, e.P2, e.Resource) ||
            NumberOnList(0x2F0, projectile) || StoredNumberOnList(0x808, secondary)) return true;
        bool hasPower = e.Power is >= 0 and <= 9;
        if (hasPower && (!self || spell.Hostile) && Int(0x398 + e.Power * 4) != 0) return true;
        if (self || secondary == 4) return false;
        if (OpcodeBlocked(0x510, e.Op, e.P1, e.P2, e.Resource) || NumberOnList(0x4D8, projectile) || SpellOnList(0x798, spell.ResRef) ||
            NumberOnList(0x610, school) || NumberOnList(0x680, school) ||
            NumberOnList(0x648, secondary) || NumberOnList(0x6B8, secondary) ||
            StoredNumberOnList(0x7D0, school) || StoredNumberOnList(0x840, school) ||
            StoredNumberOnList(0x878, secondary)) return true;
        return hasPower && !explosion && (e.Resistance & 4) == 0 &&
            (Int(0x548 + e.Power * 4) != 0 || Int(0x570 + e.Power * 8) != 0 ||
             Int(0x5C0 + e.Power * 8) != 0 || Int(0x928 + e.Power * 8) != 0);
    }
}
