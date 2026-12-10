using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using BGOverlay.Resources;

namespace BGOverlay
{
    public class SPLReader
    {
        private readonly Lazy<Bitmap> castingIcon;
        private readonly Lazy<SpellAbility[]> abilities;
        public int School { get; }
        public int SecondaryType { get; }
        public int SpellType { get; }
        public int SpellLevel { get; }
        public bool Hostile { get; }
        public string ResRef { get; }

        public SpellAbility ForLevel(int level)
        {
            var headers = abilities?.Value;
            if (headers == null || headers.Length == 0) return null;
            var selected = headers[0];
            foreach (var header in headers)
            {
                if (header.MinimumLevel > level) break;
                selected = header;
            }
            return selected;
        }

        public SPLReader(ResourceManager resourceManager, string splFilename)
        {
            var spell = resourceManager.ReadResource(splFilename.ToUpperInvariant());
            if (spell == null || spell.Length < 0x72) return;
            Name1 = resourceManager.GetStrRefText(BitConverter.ToInt32(spell, 0x08));
            Name2 = resourceManager.GetStrRefText(BitConverter.ToInt32(spell, 0x0C));
            IconBAM = HeaderIcon(spell);
            School = spell[0x25];
            ResRef = System.IO.Path.GetFileNameWithoutExtension(splFilename).ToUpperInvariant();
            SpellType = BitConverter.ToUInt16(spell, 0x1C);
            SpellLevel = BitConverter.ToInt32(spell, 0x34);
            Hostile = (BitConverter.ToInt32(spell, 0x18) & 0x400) != 0;
            SecondaryType = spell[0x27];
            // Only targeting needs the ability effects. Icon-only readers retain no SPL bytes.
            abilities = new Lazy<SpellAbility[]>(() => SpellAbility.Read(resourceManager, ResRef));
            SpellDescription = resourceManager.GetStrRefText(BitConverter.ToInt32(spell, 0x50));

            var abilityIcon = ReadAbilityIcon(spell);
            castingIcon = new Lazy<Bitmap>(() => resourceManager.GetBAMReader(IconBAM)?.Image
                ?? resourceManager.GetBAMReader(abilityIcon)?.Image);
        }

        internal Bitmap CastingIcon => castingIcon?.Value;

        internal static string HeaderIcon(byte[] spell) =>
            Encoding.ASCII.GetString(spell, 0x3A, 8).Split('\0')[0];

        internal static string ReadAbilityIcon(byte[] spell)
        {
            int offset = BitConverter.ToInt32(spell, 0x64);
            int count = BitConverter.ToUInt16(spell, 0x68);
            const int abilitySize = 40;
            if (offset < 0x72 || offset > spell.Length - count * abilitySize) return null;

            for (int i = 0; i < count; i++)
            {
                var icon = Encoding.ASCII.GetString(spell, offset + i * abilitySize + 4, 8).Split('\0')[0];
                if (!string.IsNullOrWhiteSpace(icon)) return icon;
            }
            return null;
        }

        private static IEnumerable<int> EffectOffsets(byte[] spell, bool includeCastingEffects)
        {
            if (spell == null || spell.Length < 0x72) yield break;
            int abilities = BitConverter.ToInt32(spell, 0x64);
            int count = BitConverter.ToUInt16(spell, 0x68);
            int effects = BitConverter.ToInt32(spell, 0x6A);
            if (abilities < 0 || effects < 0 || abilities > spell.Length - count * 40) yield break;
            for (int i = includeCastingEffects ? -1 : 0; i < count; i++)
            {
                int ability = abilities + i * 40;
                int length = BitConverter.ToUInt16(spell, i < 0 ? 0x70 : ability + 0x1E);
                int first = BitConverter.ToUInt16(spell, i < 0 ? 0x6E : ability + 0x20);
                if (effects > spell.Length - (first + length) * 48) continue;
                for (int j = first; j < first + length; j++)
                    yield return effects + j * 48;
            }
        }

        internal static IEnumerable<(uint Id, bool Explicit)> PortraitIcons(byte[] spell)
        {
            foreach (int offset in EffectOffsets(spell, true))
            {
                var opcode = (Effect)BitConverter.ToUInt16(spell, offset);
                var id = NativeStructs.CGameEffect.StatusIcon(opcode, BitConverter.ToUInt32(spell, offset + 8),
                    BitConverter.ToUInt32(spell, offset + 0x2C));
                if (id.HasValue) yield return (id.Value, opcode == Effect.Graphics_Display_Special_Effect_Icon);
            }
        }

        internal static IEnumerable<string> CalledSpells(byte[] spell, bool includeCastingEffects = false)
        {
            foreach (int offset in EffectOffsets(spell, includeCastingEffects))
            {
                var opcode = (Effect)BitConverter.ToUInt16(spell, offset);
                if (opcode != Effect.Cast_Spell_at_Creature && opcode != Effect.Apply_Effects_List) continue;
                string helper = Encoding.ASCII.GetString(spell, offset + 0x14, 8).TrimEnd('\0');
                if (helper.Length > 0) yield return helper;
            }
        }

        public string Name1 { get; }
        public string Name2 { get; }
        public string IconBAM { get; }
        public string SpellDescription { get; }
    }
}
