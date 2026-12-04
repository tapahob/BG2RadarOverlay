using BGOverlay.Resources;
using System;
using System.Drawing;
using System.Text;
using WinApiBindings;

namespace BGOverlay.NativeStructs
{
    public class CGameEffect
    {
        public string Version { get; }
        public Effect EffectId { get; }
        public string Res { get; }
        public string Res2 { get; private set; }
        public string Res3 { get; private set; }
        public string SourceRes { get; }
        private readonly uint sourceType;
        private readonly uint special;
        private readonly IntPtr address;
        public string ScriptName { get; }
        public int Done { get; private set; }
        public uint DurationTemp { get; private set; }
        public uint Duration { get; private set; }
        public uint DurationType { get; private set; }
        public int EffectAmount { get; private set; }
        public int EffectAmount2 { get; private set; }
        public int EffectAmount3 { get; private set; }
        public int EffectAmount4 { get; private set; }
        public int EffectAmount5 { get; private set; }
        public uint dWFlags { get; private set; }
        public Bitmap Icon { get; private set; }

        public CGameEffect(IntPtr addr)
        {
            address = WinAPIBindings.ReadPointer(addr);
            addr = address + 8;
            this.Version       = WinAPIBindings.ReadString(addr, 8);
            this.EffectId      = (Effect) WinAPIBindings.ReadUInt32(addr + 0x08);
            this.Res           = Encoding.UTF8.GetString(WinAPIBindings.ReadBytes(addr + 0x28, 8));
            this.Res2          = WinAPIBindings.ReadString(addr + 0x68, 8);
            this.Res3          = WinAPIBindings.ReadString(addr + 0x70, 8);
            this.sourceType    = WinAPIBindings.ReadUInt32(addr + 0x88);
            this.special       = WinAPIBindings.ReadUInt32(addr + 0x40);
            this.SourceRes     = WinAPIBindings.ReadString(addr + 0x8C, 8);
            this.ScriptName    = WinAPIBindings.ReadString(addr + 0xA0, 32);
            this.Done          = WinAPIBindings.ReadInt32(addr + 0x110);
            this.DurationTemp  = WinAPIBindings.ReadUInt32(addr + 0x118);
            this.Duration      = WinAPIBindings.ReadUInt32(addr + 0x20);
            this.DurationType  = WinAPIBindings.ReadUInt32(addr + 0x1C);
            this.EffectAmount  = WinAPIBindings.ReadInt32(addr + 0x14);
            this.EffectAmount2 = WinAPIBindings.ReadInt32(addr + 0x58);
            this.EffectAmount3 = WinAPIBindings.ReadInt32(addr + 0x5C);
            this.EffectAmount4 = WinAPIBindings.ReadInt32(addr + 0x60);
            this.EffectAmount5 = WinAPIBindings.ReadInt32(addr + 0x64);
            this.dWFlags       = WinAPIBindings.ReadUInt32(addr + 0x18);
        }

        public Tuple<string, Bitmap, uint> getSpellName(ResourceManager resourceManager)
        {
            var res = Res.TrimEnd('\0');
            if (res.Length == 0 || res == "<ERROR>") return null;
            var filename = res + ".SPL";
            var spell = resourceManager.GetSPLReader(filename);
            var name = spell?.Name1;
            if (string.IsNullOrWhiteSpace(name) || name == "-1") return null;
            Icon = resourceManager.GetSpellImmunityIcon(spell);
            if (Configuration.DebugMode) name += " " + filename;
            return Tuple.Create(name, Icon, DurationType == 1 ? uint.MaxValue : Duration);
        }

        internal (string Key, string Name, Bitmap Icon, uint Expires)? ReadBuff(ResourceManager resourceManager)
        {
            if (address == IntPtr.Zero) return null;
            uint timing = DurationType & 0xff;
            bool timedStatus = (timing == 0 || timing == 10) && Duration != 0;
            if (EffectId == Effect.Graphics_Display_Special_Effect_Icon && !timedStatus) return null;
            bool fromItem = sourceType == 2;
            if (fromItem)
            {
                // A healing potion can leave a short animation or a delayed sound after the heal.
                if (!timedStatus ||
                    EffectId == Effect.Creature_RGB_color_fade || EffectId == Effect.Text_Display_String)
                    return null;
            }

            string filename = null;
            string name = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(SourceRes) && SourceRes != "<ERROR>")
                {
                    if (fromItem)
                    {
                        filename = SourceRes + ".ITM";
                        var item = resourceManager.GetEffectSourceItem(filename);
                        // Only potions are presented by item name. A weapon hit can still
                        // apply a recognizable condition such as poison or paralysis.
                        if (item != null && item.ItemType != 9) return ReadTimedStatus(resourceManager);
                        name = item?.ResolvedName;
                        Icon = item?.Icon;
                    }
                    else
                    {
                        filename = resourceManager.BuffSpellFilename(SourceRes);
                        var spell = resourceManager.GetSPLReader(filename);
                        name = BGEntity.DisplayName(spell?.Name1) ?? BGEntity.DisplayName(spell?.Name2);
                        Icon = spell?.CastingIcon;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error($"Could not read buff resource {filename}", ex);
            }

            name = BGEntity.DisplayName(name);
            if (name == null && Icon == null)
                return timedStatus ? ReadTimedStatus(resourceManager) : null;

            var label = name ?? "<NO IDEA>";
            if (Configuration.DebugMode && filename != null) label += " " + filename;
            // Known aliases share a label. Missing labels must never merge unrelated effects.
            string key;
            if (name != null) key = "name:" + label;
            else if (filename != null) key = "resource:" + filename.ToUpperInvariant();
            else key = "effect:" + address;
            return (key, label, Icon, DurationType == 1 ? uint.MaxValue : Duration);
        }

        private (string Key, string Name, Bitmap Icon, uint Expires)? ReadTimedStatus(ResourceManager resources)
        {
            var icon = StatusIcon(EffectId, dWFlags, special);
            return icon.HasValue ? resources.ReadPortraitBuff(icon.Value, Duration) : null;
        }

        // STATDESC rows shared by the Enhanced Editions. Some opcodes allow the
        // effect author to override the default icon through the EFF special field.
        internal static uint? StatusIcon(Effect opcode, uint flags, uint special)
        {
            switch (opcode)
            {
                case Effect.Graphics_Display_Special_Effect_Icon: return flags;
                case Effect.State_Poison: return special == 0 ? 6u : special;
                case Effect.State_Disease: return special == 0 ? 7u : special;
                case Effect.State_Unconsciousness: return special == 0 ? 14u : special;
                case Effect.HP_Regeneration: return special == 0 ? 56u : special;
                case Effect.Spell_Effect_Maze: return special == 0 ? 78u : special;
                case Effect.Protection_Stoneskin: return special == 0 ? 80u : special;
                case Effect.Charm:
                    switch (flags)
                    {
                        case 0: case 1: case 5: case 1000: case 1001: case 1005: return 0;
                        case 2: case 3: return 1;
                        case 1002: case 1003: return 43;
                        default: return null;
                    }
                case Effect.State_Confusion: return 3;
                case Effect.State_Berserking: return 4;
                case Effect.State_Blindness: return 8;
                case Effect.State_Paralyze:
                case Effect.State_Hold:
                case Effect.State_Hold_II: return 13;
                case Effect.State_Bless: return 17;
                case Effect.State_Positive_Chant: return 18;
                case Effect.Protection_From_Detection_NonDetection: return 31;
                case Effect.State_Silence: return 34;
                case Effect.State_Horror: return 36;
                case Effect.State_Haste: return flags == 1 ? 110u : 38u;
                case Effect.State_Slow: return 41;
                case Effect.State_Feeblemindedness: return 48;
                case Effect.State_Stun: return 55;
                case Effect.State_Deafness: return 112;
                case Effect.State_Infravision: return 114;
                case Effect.State_Web_Effect: return 129;
                case Effect.Overlay_Entangle: return 144;
                case Effect.Overlay_Grease: return 145;
                default: return null;
            }
        }

        internal static uint? ReadEquippedPortraitIcon(IntPtr nodeData)
        {
            var effect = WinAPIBindings.ReadPointer(nodeData);
            if (effect == IntPtr.Zero) return null;
            var data = effect + 8;
            if ((Effect)WinAPIBindings.ReadUInt32(data + 0x08) != Effect.Graphics_Display_Special_Effect_Icon)
                return null;
            return WinAPIBindings.ReadUInt32(data + 0x18);
        }

        public override string ToString()
        {
            return this.EffectId.ToString();
        }
    }
}
