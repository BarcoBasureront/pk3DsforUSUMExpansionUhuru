using System;
using System.Collections.Generic;
using System.Linq;
using pk3DS.Core.Structures;

namespace pk3DS.Core.Randomizers;

/// <summary>
/// Randomizes the numbers inside the move data itself (power, accuracy, PP, type, category), following the
/// rules of UPR-ZX: fixed-damage / OHKO / never-miss moves keep their special behaviour, and moves whose type
/// is part of how they work keep their type.
/// </summary>
public static class MoveInfoRandomizer
{
    // OHKO moves: Fissure, Guillotine, Horn Drill, Sheer Cold.
    private static readonly HashSet<int> OneHitKO = [12, 32, 90, 329];
    // Struggle, Hidden Power, Natural Gift, Weather Ball, Judgment, Techno Blast, Revelation Dance, Multi-Attack.
    private static readonly HashSet<int> TypeLocked = [165, 237, 363, 311, 449, 546, 686, 718];

    public static int Execute(Move[] moves, UniversalSettings s, Random rnd)
    {
        if (moves == null) return 0;
        int changed = 0;
        for (int i = 1; i < moves.Length; i++)
        {
            var m = moves[i];
            if (m == null) continue;
            bool damaging = m.Category != 0 && m.Power > 1;

            if (s.RandomizeMovePower && damaging && !OneHitKO.Contains(i))
            {
                int hits = Math.Max(1, (m.HitMin + m.HitMax + 1) / 2);
                int max = hits > 1 ? Math.Max(20, 120 / hits) : 150;
                m.Power = (rnd.Next(2, max / 5 + 1)) * 5; // 10..max in steps of 5
                changed++;
            }

            if (s.RandomizeMoveAccuracy && m.Accuracy is > 0 and <= 100 && !OneHitKO.Contains(i))
            {
                m.Accuracy = 30 + rnd.Next(15) * 5; // 30..100 in steps of 5
                if (m.Accuracy > 100) m.Accuracy = 100;
                changed++;
            }

            if (s.RandomizeMovePP && m.PP > 0 && i != 165)
            {
                m.PP = (rnd.Next(8) + 1) * 5; // 5..40
                changed++;
            }

            if (s.RandomizeMoveTypes && damaging && !TypeLocked.Contains(i))
            {
                m.Type = rnd.Next(18);
                changed++;
            }

            if (s.RandomizeMoveCategory && damaging)
            {
                m.Category = rnd.Next(2) + 1; // 1 physical, 2 special
                changed++;
            }
        }
        return changed;
    }

    public static bool IsGoodDamaging(Move m)
    {
        if (m == null || m.Category == 0 || m.Power <= 1) return false;
        int hits = Math.Max(1, (m.HitMin + m.HitMax + 1) / 2);
        int total = m.Power * hits;
        bool accurate = m.Accuracy >= 90 || m.Accuracy == 0;
        return total >= 100 || (total >= 50 && accurate);
    }

    /// <summary>Makes sure at least <paramref name="percent"/>% of the slots hold a good damaging move.</summary>
    public static void ForceGood(ushort[] list, IList<int> pool, Move[] moves, int percent, Random rnd)
    {
        if (list == null || pool == null || moves == null || percent <= 0) return;
        var good = pool.Where(m => m > 0 && m < moves.Length && IsGoodDamaging(moves[m])).ToList();
        if (good.Count == 0) return;
        int need = (int)Math.Ceiling(list.Length * Math.Min(100, percent) / 100.0);
        var used = new HashSet<int>(list.Select(x => (int)x));
        var notGoodSlots = Enumerable.Range(0, list.Length)
            .Where(i => !(list[i] < moves.Length && IsGoodDamaging(moves[list[i]]))).OrderBy(_ => rnd.Next()).ToList();
        int have = list.Length - notGoodSlots.Count;
        var unused = good.Where(g => !used.Contains(g)).OrderBy(_ => rnd.Next()).ToList();
        foreach (int slot in notGoodSlots)
        {
            if (have >= need || unused.Count == 0) break;
            list[slot] = (ushort)unused[0];
            unused.RemoveAt(0);
            have++;
        }
    }
}
