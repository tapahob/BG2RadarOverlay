using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BGOverlay
{
    public sealed class SpellAbility
    {
        public int MinimumLevel { get; }
        public string ResRef { get; }
        public int School { get; }
        public int SecondaryType { get; }
        public bool Hostile { get; }
        public int TargetType { get; }
        public int ProjectileId { get; }
        public SpellProjectile Projectile => projectile.Value;
        public IReadOnlyList<SpellEffect> Effects { get; }
        private readonly Lazy<SpellProjectile> projectile;

        private SpellAbility(ResourceManager resources, string name, bool item, byte[] bytes, int header, int offset, int count)
        {
            ResRef = name;
            TargetType = bytes[header + 12];
            MinimumLevel = item ? 0 : BitConverter.ToUInt16(bytes, header + 16);
            School = item ? bytes[header + 0x17] : bytes[0x25];
            SecondaryType = item ? bytes[header + 0x19] : bytes[0x27];
            Hostile = (BitConverter.ToInt32(bytes, item ? header + 0x26 : 0x18) & 0x400) != 0;
            ProjectileId = BitConverter.ToUInt16(bytes, header + (item ? 42 : 38));
            projectile = new Lazy<SpellProjectile>(() => resources.ReadSpellProjectile(ProjectileId));
            var effects = new List<SpellEffect>();
            for (int i = 0; i < count; i++, offset += 48)
            {
                int target = bytes[offset + 2];
                if (target == 2 || target == 1 && (TargetType == 5 || item && BitConverter.ToUInt16(bytes, offset) == 148))
                    effects.Add(new SpellEffect(bytes, offset, resources));
            }
            Effects = effects.AsReadOnly();
        }

        internal static SpellAbility[] Read(ResourceManager resources, string name, bool item = false)
        {
            var bytes = resources.ReadResource(name + (item ? ".ITM" : ".SPL"));
            int stride = item ? 56 : 40;
            if (bytes == null || bytes.Length < 0x72 || Encoding.ASCII.GetString(bytes, 0, 8) != (item ? "ITM V1  " : "SPL V1  "))
                return Array.Empty<SpellAbility>();
            int header = BitConverter.ToInt32(bytes, 0x64), count = BitConverter.ToUInt16(bytes, 0x68);
            int effects = BitConverter.ToInt32(bytes, 0x6A);
            if (header < 0x72 || header > bytes.Length - count * stride ||
                effects < header + count * stride || effects > bytes.Length) return Array.Empty<SpellAbility>();
            var result = new SpellAbility[count];
            for (int i = 0; i < count; i++, header += stride)
            {
                if (item && bytes[header] != 3) continue; // Only magical use abilities.
                int length = BitConverter.ToUInt16(bytes, header + 30), first = BitConverter.ToUInt16(bytes, header + 32);
                if (effects > bytes.Length - (first + length) * 48) return Array.Empty<SpellAbility>();
                result[i] = new SpellAbility(resources, name, item, bytes, header, effects + first * 48, length);
            }
            return result;
        }
    }

    // Both item on-hit previews and spell forecasts read the same V1 and external V2 effects.
    public sealed class SpellEffect
    {
        public readonly int Op, Target, Power, P1, P2, Timing, Duration, Resistance, Dice, Sides;
        public readonly int Low, High, Save, Bonus, Special, Frequency, Amount2;
        public readonly string Resource;
        public readonly int? School, SecondaryType;
        private readonly Lazy<SPLReader> child;
        private readonly Lazy<SpellEffect> external;
        private readonly ResourceManager resources;
        public SPLReader Child => child?.Value;
        public SpellEffect External => external?.Value;
        public string[] ProtectionRule(int index) => resources?.SpellProtectionRule(index);
        public int Chance => Math.Max(0, Math.Min(99, High) - Low + 1);
        private static string Ref(byte[] bytes, int offset) =>
            Encoding.ASCII.GetString(bytes, offset, 8).Split('\0')[0].ToUpperInvariant();

        internal SpellEffect(byte[] b, int p, ResourceManager resources = null)
        {
            Op = BitConverter.ToUInt16(b, p); Target = b[p+2]; Power = b[p+3];
            P1 = BitConverter.ToInt32(b,p+4); P2 = BitConverter.ToInt32(b,p+8);
            Timing = b[p+12]; Resistance = b[p+13]; Duration = BitConverter.ToInt32(b,p+14);
            High = b[p+18]; Low = b[p+19]; Resource = Ref(b,p+20);
            Dice = BitConverter.ToInt32(b,p+28); Sides = BitConverter.ToInt32(b,p+32);
            Save = BitConverter.ToInt32(b,p+36); Bonus = BitConverter.ToInt32(b,p+40); Special = BitConverter.ToInt32(b,p+44);
            this.resources = resources;
            if (resources == null || Resource.Length == 0 || Resource.Any(c => c < 32) ||
                Resource.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return;
            string name = Resource;
            if (Op == 146 || Op == 148 || Op == 326)
                child = new Lazy<SPLReader>(() => resources.GetSPLReader(name + ".SPL"));
            if (Op == 177)
                external = new Lazy<SpellEffect>(() =>
                {
                    var data = resources.ReadResource(name + ".EFF");
                    return data != null && data.Length >= 0xD0 && Encoding.ASCII.GetString(data, 0, 8) == "EFF V2.0"
                        ? new SpellEffect(data, this) : null;
                });
        }

        internal SpellEffect(byte[] b, SpellEffect parent)
        {
            Op = BitConverter.ToInt32(b,16); Power = BitConverter.ToInt32(b,24);
            P1 = BitConverter.ToInt32(b,28); P2 = BitConverter.ToInt32(b,32);
            Target = parent.Target; Timing = parent.Timing; Duration = parent.Duration;
            High = BitConverter.ToUInt16(b,44); Low = BitConverter.ToUInt16(b,46); Resource = Ref(b,48);
            Dice = BitConverter.ToInt32(b,56); Sides = BitConverter.ToInt32(b,60);
            Save = BitConverter.ToInt32(b,64); Bonus = BitConverter.ToInt32(b,68);
            Special = BitConverter.ToInt32(b,72); Frequency = BitConverter.ToInt32(b,100); Amount2 = BitConverter.ToInt32(b,96);
            School = BitConverter.ToInt32(b,76); Resistance = BitConverter.ToInt32(b,92);
            if (b.Length >= 0xD4) SecondaryType = BitConverter.ToInt32(b,0xD0);
        }
    }
}
