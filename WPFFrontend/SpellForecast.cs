using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BGOverlay;
using BGOverlay.Resources;
using static WinApiBindings.WinAPIBindings;
using Class = BGOverlay.CREReader.CLASS;

namespace WPFFrontend;

internal sealed class SpellForecast
{
    private readonly SpellTargetStats caster;
    private readonly IntPtr game;
    private readonly PriestCastingRules rules;
    private readonly ResourceManager resources;
    private readonly int level;
    private readonly bool approximate;
    private readonly byte[] portraits = new byte[24];
    private readonly int difficulty;
    private readonly bool difficultyEnabled;
    internal readonly SpellAbility Ability;
    private SpellAbility delivery;
    private SpellEffect castEffect;
    private SpellTargetStats recipient;
    private static string L(string key, params object[] args) => string.Format(RadarLocalization.Get(key), args);

    private SpellForecast(SpellAbility ability, SpellTargetStats caster, int level, bool approximate, IntPtr game,
        PriestCastingRules rules, ResourceManager resources)
    {
        this.caster = caster;
        this.game = game;
        this.rules = rules;
        this.resources = resources;
        this.level = level;
        this.approximate = approximate;
        Ability = ability;
        ReadInto(game + 0x6618, portraits, portraits.Length);
        difficultyEnabled = ReadInt32(game + 0x7D50) == 0;
        if (difficultyEnabled) difficulty = ReadInt32(game + 0x7D48);
    }

    internal static SpellForecast FromItem(SpellAbility item, IntPtr sprite, IntPtr picked, IntPtr game, PriestCastingRules rules, ResourceManager resources)
    {
        if (item == null) return null;
        var caster = SpellTargetStats.Read(sprite);
        if (caster == null) return null;
        // A scroll launches its SPL once. Its saves, missiles and footprint belong to
        // that SPL, while a thrown potion can deliver its own ITM effects directly.
        var effects = item.Effects.Where(e => !Cosmetic(e.Op)).ToArray();
        if (item.ProjectileId <= 1 && effects.Length == 1 && effects[0] is { Op: 146 or 148, P2: >= 0 and <= 2 } launch
            && launch.Child?.ResRef != null)
        {
            var child = Create(launch.Child, caster, game, rules, resources,
                launch.P2 != 1 && launch.P1 > 0 ? launch.P1 : null);
            if (child == null) return null;
            child.delivery = item;
            child.castEffect = launch;
            child.recipient = launch.Target == 1 || item.TargetType == 5 ? caster :
                picked == IntPtr.Zero ? null : SpellTargetStats.Read(picked);
            // A ground-targeted scroll still has an area while hovering empty ground.
            return child.recipient != null || child.Ability.Projectile.Area != null ? child : null;
        }
        // CItem::GetAbilityEffect initializes direct effects at level 10.
        return new SpellForecast(item, caster, 10, false, game, rules, resources);
    }

    internal static SpellForecast Create(SPLReader spell, IntPtr sprite, IntPtr game, PriestCastingRules rules, ResourceManager resources) =>
        Create(spell, SpellTargetStats.Read(sprite), game, rules, resources, null);

    private static SpellForecast Create(SPLReader spell, SpellTargetStats caster, IntPtr game, PriestCastingRules rules, ResourceManager resources, int? fixedLevel)
    {
        if (caster == null || spell == null) return null;
        bool approximate = false;
        var level = fixedLevel ?? CastingLevel(spell, caster, game, rules, resources, out approximate);
        if (level == null || spell.ForLevel(level.Value) is not { } ability) return null;
        return new SpellForecast(ability, caster, level.Value, approximate, game, rules, resources);
    }

    private static int? CastingLevel(SPLReader spell, SpellTargetStats caster, IntPtr game, PriestCastingRules rules,
        ResourceManager resources, out bool approximate)
    {
        approximate = false;
        int first = caster.Short(0x46), second = caster.Short(0x48), third = caster.Short(0x4A);
        var cls = caster.ClassId;
        int level;
        if (spell.SpellType == 2)
        {
            int bonus = caster.Short(0xD6);
            level = cls switch
            {
                Class.FIGHTER_CLERIC or Class.FIGHTER_DRUID => second + bonus,
                Class.FIGHTER_MAGE_CLERIC => third + bonus,
                Class.CLERIC or Class.DRUID or Class.SHAMAN or Class.CLERIC_MAGE or Class.CLERIC_THIEF or
                Class.CLERIC_RANGER or Class.PALADIN or Class.RANGER => first + bonus,
                _ => (int)cls is < 1 or > 21 ? first + bonus : 1
            };
            if (cls is Class.PALADIN or Class.RANGER)
            {
                int? adjustment = rules.Adjustment(cls);
                if (adjustment == null)
                {
                    // Slot progression is only a fallback estimate on an unrecognized engine.
                    adjustment = 1 - resources.FirstPriestSlotLevel(cls);
                    if (adjustment == null) return null;
                    approximate = true;
                }
                level += adjustment.Value;
            }
        }
        else if (spell.SpellType == 1)
        {
            int bonus = caster.Short(0xD4);
            level = cls switch
            {
                Class.FIGHTER_MAGE or Class.FIGHTER_MAGE_THIEF or Class.CLERIC_MAGE or Class.FIGHTER_MAGE_CLERIC => second + bonus,
                Class.MAGE or Class.SORCERER or Class.BARD or Class.MAGE_THIEF => first + bonus,
                _ => (int)cls is < 1 or > 21 ? first + bonus : 1
            };
            if (resources.ResolveKitMask(caster.Kit) < 0)
            {
                int row = Math.Max(1, level) - 1, col = ReadByte(caster.Sprite + 0x4C87);
                int columns = ReadInt16(game + 0x25D0);
                var cell = col < columns && row < ReadInt16(game + 0x25D2)
                    ? ReadPointer(game + 0x25C0) + (row * columns + col) * 8 : game + 0x25C8;
                if (!int.TryParse(ReadString(ReadPointer(cell)), out int shift)) return null;
                int[] minimum = [1, 3, 5, 7, 9, 12, 14, 16, 18];
                level = Math.Max(minimum[Math.Clamp(spell.SpellLevel - 1, 0, 8)], Math.Max(1, level) + shift);
            }
        }
        else
        {
            int count = caster.ClassCount;
            level = (first + (count >= 2 ? second : 0) + (count == 3 ? third : 0) + count - 1) / count;
        }
        return Math.Max(1, level);
    }

    internal string Label(IntPtr sprite, bool primary)
    {
        if (castEffect != null && recipient == null) return null;
        var target = sprite == caster.Sprite ? caster : SpellTargetStats.Read(sprite);
        if (target == null) return null;
        bool party = false;
        for (int i = 0; i < portraits.Length; i += 4)
            if (BitConverter.ToInt32(portraits, i) == target.Id) party = true;
        var result = new Target(this, target, primary, party);
        try
        {
            double gate = 1;
            if (castEffect != null)
            {
                var launch = new Target(this, recipient, true, false);
                gate = launch.Pass(castEffect, delivery, false) * launch.FailSave(castEffect, delivery.School);
            }
            var launchRoll = Roll.Limit(null, 0, RollKind.Gate, 0, gate, 1);
            result.AddSpell(Ability, level, gate, 1, castEffect?.Op == 146 && castEffect.P2 == 2 && !Ability.Projectile.IgnoreCenter, 0, launchRoll);
        }
        catch (InvalidOperationException) { return null; } // A list changed while the target was being sampled.
        if (!result.Detailed) return result.ShortLabel();
        if (result.Lines.Count == 0) return null;
        if (result.DamageLines > 1 && result.VariableComponents <= 1 && !result.Partial)
            result.Lines.Add(L("Str_ForecastTotalRange", result.Total));
        if (approximate || result.Approximate) result.Lines.Add(L("Str_ForecastApproximate"));
        if (Ability.Projectile.Repeats) result.Lines.Insert(0, L("Str_ForecastPulse"));
        if (Ability.Projectile.Hits > 1) result.Lines.Insert(0, L("Str_ForecastVolleyRange", Ability.Projectile.Hits));
        return string.Join("\n", result.Lines.Distinct());
    }

    private readonly record struct DamageRange(long Min, long Max)
    {
        internal static DamageRange Empty => new(long.MaxValue, long.MinValue);
        internal DamageRange Include(long value) => new(Math.Min(Min, value), Math.Max(Max, value));
        internal DamageRange Volley(int hits) => new(Min * hits, Max * hits);
        public static DamageRange operator +(DamageRange a, DamageRange b) => new(a.Min + b.Min, a.Max + b.Max);
        public override string ToString() => $"{Min}–{Max}";
    }

    // Effects delivered together share their percentile, resistance and saving throws.
    // A subspell or a new missile gets its own rolls. Keep the parent requirements so
    // two damage components behind the same gate only count that gate once.
    private enum RollKind { Gate, Percentile, Resistance, Image, SaveSpell, SaveBreath, SaveDeath, SaveWand, SavePoly }
    private sealed record Roll(Roll Parent, int Scope, RollKind Kind, double Low, double High, int Hits)
    {
        internal static Roll Limit(Roll parent, int scope, RollKind kind, double low, double high, int hits) =>
            low <= 0 && high >= 1 ? parent : new(parent, scope, kind, low, high, hits);

        internal static (double? Chance, DamageRange Damage) FullHit(List<(Roll Rolls, DamageRange Damage)> parts,
            int fixedScope = -1, double percentile = 0)
        {
            var limits = new Dictionary<(int, RollKind), Roll>();
            DamageRange damage = default;
            foreach (var part in parts)
            {
                if (fixedScope >= 0 && !Active(part.Rolls, fixedScope, percentile)) continue;
                damage += part.Damage;
                for (var r = part.Rolls; r != null; r = r.Parent)
                {
                    if (r.Scope == fixedScope && r.Kind == RollKind.Percentile) continue;
                    var key = (r.Scope, r.Kind);
                    limits[key] = limits.TryGetValue(key, out var prev)
                        ? r with { Low = Math.Max(prev.Low, r.Low), High = Math.Min(prev.High, r.High) } : r;
                }
            }
            if (damage.Max == 0) return (0, damage);
            double chance = 1;
            foreach (var r in limits.Values)
            {
                if (r.Kind == RollKind.Percentile && r.Low >= r.High)
                {
                    // Alternative damage types on one percentile roll cannot be added.
                    // Weight each distinct interval by how often the game selects it.
                    if (fixedScope >= 0 || r.Hits != 1) return (null, default);
                    var edges = new SortedSet<double> { 0, 1 };
                    var alternatives = new List<Roll>();
                    foreach (var part in parts)
                        for (var p = part.Rolls; p != null; p = p.Parent)
                            if (p.Scope == r.Scope && p.Kind == r.Kind)
                            {
                                alternatives.Add(part.Rolls);
                                edges.Add(p.Low);
                                edges.Add(p.High);
                            }
                    double start = 0, total = 0;
                    var range = DamageRange.Empty;
                    foreach (double end in edges)
                    {
                        if (end <= start) continue;
                        double middle = (start + end) / 2, weight = end - start;
                        start = end;
                        if (!alternatives.Any(path => Active(path, r.Scope, middle))) continue;
                        var branch = FullHit(parts, r.Scope, middle);
                        if (!branch.Chance.HasValue) return (null, default);
                        total += weight * branch.Chance.Value;
                        if (branch.Damage.Max > 0) range = range.Include(branch.Damage.Min).Include(branch.Damage.Max);
                    }
                    return (total, range == DamageRange.Empty ? default : range);
                }
                chance *= Math.Pow(Math.Max(0, r.High - r.Low), r.Hits);
            }
            return (chance, damage);
        }

        private static bool Active(Roll path, int scope, double value)
        {
            for (var r = path; r != null; r = r.Parent)
                if (r.Scope == scope && r.Kind == RollKind.Percentile && (value < r.Low || value >= r.High)) return false;
            return true;
        }
    }

    private static bool Cosmetic(int op) => op is 7 or 8 or 9 or 41 or 50 or 51 or 52 or 61 or 139
        or 140 or 141 or 142 or 174 or 215 or 240 or 327 or 330;

    private static bool HiddenProtection(int op) => (Effect)op is
        Effect.Protection_From_Projectile or Effect.Protection_from_Creature_Type or
        Effect.Protection_from_Opcode or Effect.Protection_from_Weapons or
        Effect.Overlay_Protection_from_Normal_Missiles_Cylinder or Effect.Spell_Protection_from_Spell or
        Effect.Text_Protection_from_Display_Specific_String or Effect.Protection_Backstab or
        Effect.Protection_From_Tracking or Effect.Protection_from_Timestop or
        Effect.Protection_from_Resource or Effect.Protection_Immunity_to_Resource_and_Message;

    private sealed class Target(SpellForecast cast, SpellTargetStats target, bool primary, bool party)
    {
        internal readonly List<string> Lines = new();
        internal bool Partial;
        internal bool Approximate;
        internal readonly bool Detailed = Configuration.NerdMode;
        private readonly List<(Roll Rolls, DamageRange Damage)> damageParts = new();
        private bool hasDamage;
        private double? effectChance, tickChance;
        private DamageRange tickRange;
        private int scopeCounter;

        internal string ShortLabel()
        {
            var full = hasDamage ? Roll.FullHit(damageParts) : default;
            double? chance = hasDamage ? full.Chance : tickChance ?? effectChance;
            if (chance == null) return null;
            string label = $"{chance.Value * 100:0.#}%";
            if (hasDamage) label += " · " + L("Str_ForecastShortDamage", full.Damage);
            if (tickChance.HasValue) label += " · " + L("Str_ForecastShortTick", tickRange);
            return label;
        }
        internal int DamageLines;
        internal DamageRange Total;
        internal int VariableComponents;
        private double magicResistance = target.Short(0x26);
        private int budget = 256;
        private readonly HashSet<string> path = new(StringComparer.OrdinalIgnoreCase);
        private bool Self => cast.caster.Sprite == target.Sprite;

        internal void AddSpell(SpellAbility ability, int casterLevel, double gate, int hits, bool bypassMR, int depth, Roll parent)
        {
            if (ability != null && !ability.Projectile.AcceptsAllegiance(cast.caster.Allegiance, target.Allegiance)) return;
            if (ability == null || depth >= 6 || !path.Add(ability.ResRef)) { Partial = true; return; }
            int breathFaces = 20;
            int scope = ++scopeCounter;
            hits *= ability.Projectile.Hits;
            foreach (var e in ability.Effects)
            {
                if (--budget < 0) { Partial = true; break; }
                if (e.Op is 318 or 324 && e.Resource == ability.ResRef && e.Timing is 0 or 1 or 9)
                {
                    if (RuleStat(e, e.P2) == 0x109)
                    {
                        if (!target.CanEvade) continue;
                        int failed = Math.Clamp(target.Short(0x1A) - 1, 0, 20);
                        double protection = Pass(e, ability, bypassMR) * FailSave(e, ability.School);
                        if (protection == 1 && breathFaces > 0)
                        {
                            double fraction = Math.Min(failed, breathFaces) / (double)breathFaces;
                            gate *= fraction;
                            if (!Detailed) parent = Roll.Limit(parent, ++scopeCounter, RollKind.Gate, 0, fraction, hits);
                            breathFaces = Math.Min(failed, breathFaces);
                        }
                        else if (protection != 0) Partial = true;
                    }
                    else
                    {
                        var matches = MatchRule(e, e.P2, 0);
                        if (matches == null) Partial = true;
                        else if (matches.Value)
                        {
                            double fraction = 1 - Pass(e, ability, bypassMR) * FailSave(e, ability.School);
                            gate *= fraction;
                            if (!Detailed) parent = Roll.Limit(parent, ++scopeCounter, RollKind.Gate, 0, fraction, hits);
                        }
                    }
                    continue;
                }
                AddEffect(e, ability, casterLevel, gate, hits, bypassMR, depth, breathFaces, parent, scope);
            }
            path.Remove(ability.ResRef);
        }

        internal double FailSave(SpellEffect e, int school) => FailSave(e, school, 20, out _);

        private double FailSave(SpellEffect e, int school, int breathFaces, out RollKind roll)
        {
            roll = RollKind.SaveSpell;
            int mask = e.Save & 31;
            if (mask == 0) return 1;
            ReadOnlySpan<int> offsets = [0x1C, 0x1A, 0x14, 0x16, 0x18];
            int best = 20;
            for (int i = 0; i < offsets.Length; i++)
                if ((mask & (1 << i)) != 0 && target.Short(offsets[i]) <= best)
                {
                    best = target.Short(offsets[i]);
                    roll = (RollKind)((int)RollKind.SaveSpell + i);
                }
            long bonus = e.Bonus;
            if (school is >= 0 and < 12) bonus += target.Short(0x20C + school * 2);
            if (school is >= 1 and <= 8)
            {
                int specialist = 1 << (school + 5);
                if ((target.Kit & 0xFFFF) == specialist) bonus += 2;
                if ((cast.caster.Kit & 0xFFFF) == specialist) bonus -= 2;
            }
            int faces = breathFaces > 0 && mask == 2 ? breathFaces : 20;
            return best == 20 ? (bonus < 20 ? 1 : 0) : Math.Clamp(best - bonus - 1, 0, faces) / (double)faces;
        }

        private bool? Condition(SpellEffect e)
        {
            if (e.Op == 209) return target.CurrentHP < 60;
            if (e.Op == 210) return target.CurrentHP < 90 && !target.ImmuneTo(45, 0, 0);
            if (e.Op is 55 or 175 or 177 or 185 or 109)
            {
                if (e.P1 == 0) return true;
                int? actual = target.Identity(e.P2);
                if (actual == null || e.P2 is 2 or 5 or 8 or 9) return null; // IDS ranges, composite classes and kits
                return actual == e.P1;
            }
            return e.Op == 326 ? ((e.Special & ~2) == 0 ? MatchRule(e, e.P2, 0) : null) : true;
        }

        private static bool Number(string s, out int n) => s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? int.TryParse(s.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out n) : int.TryParse(s, out n);

        private static int? RuleStat(SpellEffect e, int index) =>
            e.ProtectionRule(index) is { Length: >= 4 } row && Number(row[1], out int stat) ? stat : null;

        private bool? MatchRule(SpellEffect e, int index, int depth)
        {
            if (depth >= 12 || --budget < 0) return null;
            var row = e.ProtectionRule(index);
            if (row == null || row.Length < 4 || !Number(row[1], out int stat)) return null;
            var subject = e.Op == 326 && (e.Special & 2) != 0 ? cast.caster : target;
            if (stat is 0x100 or 0x101) return (subject.Sprite == cast.caster.Sprite) == (stat == 0x100);
            if (!Number(row[2], out int value) || !Number(row[3], out int relation)) return null;
            if (stat is 0x103 or 0x104)
            {
                var match = MatchRule(e, relation, depth + 1);
                if (match != true) match |= MatchRule(e, value, depth + 1);
                return stat == 0x103 ? match : !match;
            }
            int? actualStat = subject.RuleStat(stat);
            if (actualStat == null) return null;
            if (value == -1) value = e.P1;
            int actual = actualStat.Value, compare = actual.CompareTo(value);
            return relation switch { 0 => compare <= 0, 1 => compare == 0, 2 => compare < 0, 3 => compare > 0,
                4 => compare >= 0, 5 => compare != 0, 6 => (actual & ~value) == 0, 7 => (actual & value) == value,
                8 => (actual & value) != 0, 9 => (actual & value) == 0, 10 => (actual & ~value) != 0,
                11 => (actual & value) != value, _ => null };
        }

        internal double Pass(SpellEffect e, SpellAbility ability, bool bypassMR)
        {
            bool blocked = target.Blocked(e, ability, ability.Projectile.Impact, ability.Projectile.Explosion, Self)
                || (e.Save & (primary ? 0x400 : 0x800)) != 0;
            if (e.Op != 12 && (e.Dice > 0 && target.MaxLevel > e.Dice || e.Sides > 0 && target.MaxLevel < e.Sides))
                blocked = true;
            double pass = blocked ? 0 : e.Chance / 100.0;
            // Slay creates a second effect, opcode 13 with death type 4.
            if (e.Op == 55 && target.ImmuneTo(13, 0, 4)) pass = 0;
            if (e.Op == 25 && (target.Int(0xF4) > 0 || target.Int(0x2E0) > 0 ||
                target.Images > 0 && (e.Save & 0x1000000) == 0)) pass = 0;
            if ((e.Resistance & 3) == 1 && !bypassMR && (!Self || ability.Projectile.IgnoreCenter) && pass > 0)
                pass *= 1 - Math.Clamp(magicResistance, 0, 100) / 100;
            return pass;
        }

        private void AddEffect(SpellEffect e, SpellAbility ability, int casterLevel,
            double gate, int hits, bool bypassMR, int depth, int breathFaces, Roll parent, int scope)
        {
            if (Cosmetic(e.Op) || HiddenProtection(e.Op)) return;
            var condition = Condition(e);
            if (condition == null || (e.Save & 0x3E0) != 0) { Partial = true; return; }
            if (condition == false && e.Op is 326 or 177) return;
            double localPass = condition == false ? 0 : Pass(e, ability, bypassMR);
            double pass = gate * localPass;
            double fail = FailSave(e, e.School ?? ability.School, breathFaces, out var saveRoll);
            if (!Detailed && localPass > 0)
            {
                parent = Roll.Limit(parent, scope, RollKind.Percentile, e.Low / 100.0, Math.Min(1, (e.High + 1) / 100.0), hits);
                parent = Roll.Limit(parent, scope, RollKind.Resistance, 0, Math.Clamp(localPass * 100 / e.Chance, 0, 1), hits);
            }
            else if (!Detailed) parent = Roll.Limit(parent, scope, RollKind.Gate, 0, 0, hits);
            if (e.Op == 12) { DamageEffect(e, pass, fail, hits, parent, scope, saveRoll); return; }
            if (!Detailed) parent = Roll.Limit(parent, scope, saveRoll, 0, fail, hits);
            double chance = pass * fail;
            if (e.Op == 177)
            {
                if (e.External == null || depth >= 5) { Partial = true; return; }
                AddEffect(e.External, ability, casterLevel, chance, hits, bypassMR, depth + 1, breathFaces, parent, scope);
                return;
            }
            if (e.Op is 326 or 146)
            {
                var child = e.Child;
                if (child?.ResRef == null || e.Op == 146 && e.P2 is < 0 or > 2) { Partial = true; return; }
                int? childLevel = casterLevel;
                if (e.Op == 146)
                {
                    bool estimated = false;
                    childLevel = e.P2 != 1 && e.P1 > 0 ? e.P1 :
                        CastingLevel(child, cast.caster, cast.game, cast.rules, cast.resources, out estimated);
                    Approximate |= estimated;
                }
                if (childLevel == null) { Partial = true; return; }
                var header = child.ForLevel(childLevel.Value);
                bool ignoresMR = (e.Op == 326 || e.P2 == 2) && header?.Projectile.IgnoreCenter != true;
                AddSpell(header, childLevel.Value, chance, hits, ignoresMR, depth + 1, parent);
                return;
            }
            if (e.Op is 148 or 183 or 232 or 283 or 333 || e.Op > 399)
            { Partial = true; return; }
            string key = "Effect_" + (Effect)e.Op;
            if (!RadarLocalization.TryGet(key, out string name)) { Partial = true; return; }
            if (e.Op == 55 && e.P1 == 0) name = L("Effect_Death_Instant_Death");
            if (e.Op == 166 && chance > 0 && e.Timing is 0 or 1 or 9 or 10)
            {
                // Keep using the last known resistance if the change is conditional.
                if (chance < 1 || e.P2 is < 0 or > 2) Partial = true;
                else magicResistance = e.P2 switch
                { 0 => magicResistance + e.P1, 1 => e.P1, _ => magicResistance * e.P1 / 100 };
            }
            if (e.Op is 25 or 78 && e.P2 is >= 0 and <= 3 || e.Op == 25 && e.P2 == 4)
            {
                PeriodicDamage(e, name, chance, parent);
                return;
            }
            if (Detailed) Lines.Add(L("Str_ForecastEffect", name, chance * 100));
            else if (effectChance == null || effectIsAuxiliary && !Auxiliary(e.Op))
            {
                effectChance = chance;
                effectIsAuxiliary = Auxiliary(e.Op);
            }
        }

        private bool effectIsAuxiliary;
        private static bool Auxiliary(int op) => op is 166 or 321 or 328;

        private long AdjustDamage(long damage, int general, int typed, int resistance, bool ignoreDifficulty)
        {
            damage += damage * general / 100;
            damage += damage * typed / 100;
            damage -= damage * resistance / 100;
            if (party && cast.difficultyEnabled && !ignoreDifficulty)
            {
                damage += damage * cast.difficulty / 100;
                if (target.Short(4) < 14 && damage > target.Short(4)) damage = target.Short(4) - 1;
            }
            return damage;
        }

        private void PeriodicDamage(SpellEffect e, string name, double chance, Roll parent)
        {
            int amount = e.P2 switch { 2 => e.P1, 4 => e.Amount2, _ => 1 };
            long seconds = Math.Max(1, e.Frequency) * (e.P2 is 3 or 4 ? Math.Max(1L, e.P1) : 1);
            long damage = AdjustDamage(amount, cast.caster.Short(0x1F6), cast.caster.Short(0x202), target.Short(0xC0), false);
            if (target.ImmuneTo(12, amount, 32 << 16) || e.P2 == 0 && e.P1 <= 0 ||
                e.P2 == 1 && (long)target.CurrentHP * e.P1 < 100) damage = 0;
            // Recurring poison can be cured, slowed or refreshed. Quote one tick
            // at its actual frequency without adding an assumed lifetime to direct damage.
            long tick = chance > 0 ? Math.Max(0, damage) : 0;
            if (Detailed) Lines.Add(L("Str_ForecastPeriodicRange", name, chance * 100, new DamageRange(tick, tick), seconds));
            else if (!tickChance.HasValue) // The compact label quotes the first periodic clock.
            {
                tickChance = tick > 0 ? chance : 0;
                tickRange = new DamageRange(tick, tick);
                // Include application in a mixed spell's full-hit chance. Quote the
                // recurring amount separately because its duration can change in combat.
                if (tick > 0) damageParts.Add((parent, default));
            }
        }

        private void DamageEffect(SpellEffect e, double pass, double fail, int hits, Roll parent, int scope, RollKind saveRoll)
        {
            int type = (int)((uint)e.P2 >> 16);
            (int resist, int bonus) = type switch
            {
                0 or 2048 => (0x2E, 9), 1 => (0x24, 4), 2 => (0x20, 2), 4 => (0x22, 3),
                8 => (0x1E, 1), 16 => (0x30, 8), 32 => (0xC0, 6), 64 => (0xBE, 5),
                128 => (0x32, 10), 256 => (0x2C, 7), 512 => (0x28, 1), 1024 => (0x2A, 2), _ => (-1, 0)
            };
            if (resist < 0 || (e.Special & 0x16) != 0 || e.Dice is < 0 or > 60 || e.Sides is < 0 or > 100 ||
                e.Dice * e.Sides > 1024) { Partial = true; return; }
            if (type is 0 or 16 or 128 or 256 or 2048 && (target.Int(0xF4) > 0 || target.Int(0x2E0) > 0)) pass = 0;
            if (target.Images > 0 && (e.Save & 0x1000000) == 0 && type != 32)
            {
                double chance = Math.Clamp(1 - target.Short(0x42), 0, target.Images + 1) / (double)(target.Images + 1);
                pass *= chance;
                if (!Detailed) parent = Roll.Limit(parent, scope, RollKind.Image, 0, chance, hits);
            }

            var rolls = SpellDamageRoll.Distribution(e.Dice, e.Sides, target.Short(0x42));
            int resistance = target.Short(resist);
            int general = cast.caster.Short(0x1F6), typed = cast.caster.Short(0x1F6 + 2 * bonus);
            bool saveHalf = (e.Special & 256) != 0, failHalf = (e.Special & 512) != 0;
            var failedSave = DamageRange.Empty;
            var madeSave = DamageRange.Empty;
            double damageChance = 0;
            int mode = e.P2 & 0xFFFF;
            if (mode > 3) { Partial = true; return; }
            for (int roll = 0; roll < rolls.Length; roll++)
            {
                if (rolls[roll] <= 0) continue;
                long damage = (long)e.P1 + roll;
                if (mode == 0) damage = AdjustDamage(damage, general, typed, resistance, (e.Save & 0x2000000) != 0);
                damage = mode switch { 1 => target.CurrentHP - Math.Min(target.Short(4), damage),
                    2 => target.CurrentHP - target.CurrentHP * damage / 100,
                    3 => target.CurrentHP * damage / 100, _ => damage };
                long capped(long n)
                {
                    if ((e.Special & 64) != 0 || type == 2048)
                        n = Math.Min(n, target.CurrentHP - Math.Max(type == 2048 ? 1 : 0, target.Int(0xE0)));
                    if ((e.Special & 128) != 0) n = Math.Min(n, cast.caster.Short(4) - cast.caster.CurrentHP);
                    return Math.Max(0, n);
                }
                long onFail = capped(failHalf && mode == 0 ? damage / 2 : damage);
                long onSave = saveHalf ? capped(mode == 0 ? damage / 2 : damage) : 0;
                failedSave = failedSave.Include(onFail);
                madeSave = madeSave.Include(onSave);
                if (onFail > 0) damageChance += rolls[roll] * fail;
                if (onSave > 0) damageChance += rolls[roll] * (1 - fail);
            }
            if (!Detailed)
            {
                hasDamage = true;
                if (pass > 0 && failedSave.Max > 0 && (fail > 0 || madeSave.Max > 0))
                {
                    if (!saveHalf || !failHalf && mode == 0)
                        parent = Roll.Limit(parent, scope, saveRoll, 0, fail, hits);
                    damageParts.Add((parent, (fail > 0 ? failedSave : madeSave).Volley(hits)));
                }
                return;
            }
            string name = L("Hit_Damage" + type);
            if (e.Timing is 3 or 4 or 5 && e.Duration > 0) name += " · " + L("Hit_After", e.Duration);
            var range = fail > 0 ? failedSave : madeSave;
            if (saveHalf && fail < 1 && fail > 0)
                range = range.Include(madeSave.Min).Include(madeSave.Max);
            if (pass == 0) range = default;

            if (pass > 0 && range.Max > 0 && saveHalf && !failHalf && fail > 0 && fail < 1)
                Lines.Add(L("Str_ForecastSaveRanges", name, pass * fail * 100, failedSave.Volley(hits),
                    pass * (1 - fail) * 100, madeSave.Volley(hits)));
            else
                Lines.Add(L("Str_ForecastDamageRange", name, pass * damageChance * 100, range.Volley(hits)));

            // The component line gives damage on application, like a weapon on hit.
            // The total also includes the possibility of a component being negated.
            var possible = range.Volley(hits);
            bool canMiss = pass < 1 || (!saveHalf && fail < 1);
            long minimum = canMiss ? 0 : possible.Min;
            Total = new DamageRange(Total.Min + minimum, Total.Max + possible.Max);
            DamageLines++;
            // Two conditional components can be mutually exclusive on the same game roll.
            if (possible.Max > 0 && (canMiss || saveHalf && fail > 0 && fail < 1)) VariableComponents++;
        }
    }

}
