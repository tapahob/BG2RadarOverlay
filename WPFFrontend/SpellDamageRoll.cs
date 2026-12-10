using System;
using System.Collections.Generic;

namespace WPFFrontend;

internal static class SpellDamageRoll
{
    // Keep the reachable rolls and their weights. Integer rounding can make some
    // outcomes deal zero HP, which also changes the displayed chance of damage.
    private static readonly Dictionary<(int, int, int), double[]> cache = new();
    internal static double[] Distribution(int count, int sides, int luck)
    {
        sides = Math.Max(1, sides);
        luck = Math.Clamp(luck, -sides, sides);
        var key = (count, sides, luck);
        lock (cache)
        {
            if (cache.TryGetValue(key, out var rolls)) return rolls;
            rolls = [1];
            for (int die = 0; die < count; die++)
            {
                var next = new double[rolls.Length + sides];
                for (int sum = 0; sum < rolls.Length; sum++)
                    for (int face = 1; face <= sides; face++)
                        next[sum + Math.Clamp(face - luck, 1, sides)] += rolls[sum] / sides;
                rolls = next;
            }
            if (cache.Count >= 128) cache.Clear();
            return cache[key] = rolls;
        }
    }
}
