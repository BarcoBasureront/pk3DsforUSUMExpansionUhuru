using System;
using System.Collections.Generic;
using System.Linq;
using pk3DS.Core.Structures;
using pk3DS.Core.Structures.PersonalInfo;

namespace pk3DS.Core.Randomizers;

/// <summary>Randomizes the Pokémon sets of the Battle Tree / Battle Royal (species, moves, nature, EVs and item).</summary>
public sealed class MaisonRandomizer
{
    public bool SimilarStrength = true;
    public bool NoLegendaries = true;
    public bool FullyEvolvedOnly;

    private readonly GameConfig Config;
    private readonly Random rnd = Util.Rand;
    private readonly int MaxSpecies;

    // Legendaries and mythicals of generations 8 and 9 (the game's own lists stop at generation 7).
    private static readonly int[] Gen89Special =
    [
        808, 809, 888, 889, 890, 891, 892, 893, 894, 895, 896, 897, 898, 905,
        1001, 1002, 1003, 1004, 1007, 1008, 1014, 1015, 1016, 1017, 1024, 1025,
    ];

    // Leftovers, Life Orb, Choice Band/Scarf/Specs, Focus Sash, Sitrus, Lum, Expert Belt, Assault Vest, Weakness Policy,
    // Rocky Helmet, Muscle Band, Wise Glasses, Scope Lens.
    private const int Leftovers = 234, LifeOrb = 270, ChoiceBand = 220, ChoiceScarf = 287, ChoiceSpecs = 297, FocusSash = 275,
        Sitrus = 158, Lum = 157, ExpertBelt = 268, AssaultVest = 640, WeaknessPolicy = 639, RockyHelmet = 540,
        MuscleBand = 266, WiseGlasses = 267, ScopeLens = 232, Eviolite = 538, BlackSludge = 281;

    public MaisonRandomizer(GameConfig config)
    {
        Config = config;
        MaxSpecies = config.Info?.MaxSpeciesID ?? config.MaxSpeciesID;
    }

    private bool IsFinal(int species) =>
        Config.Evolutions == null || species >= Config.Evolutions.Length ||
        Config.Evolutions[species].PossibleEvolutions.All(e => e.Species == 0);

    private List<int> BuildPool()
    {
        var special = new HashSet<int>(Legal.Legendary_USUM.Concat(Legal.Mythical_USUM).Concat(Gen89Special));
        var pool = new List<int>();
        for (int s = 1; s <= MaxSpecies && s < Config.Personal.Table.Length && s < Config.Learnsets.Length; s++)
        {
            if (Config.Personal[s] == null || Config.Personal[s].BST <= 0) continue;
            if (Config.Learnsets[s]?.Moves == null || !Config.Learnsets[s].Moves.Any(IsUsable)) continue;
            if (NoLegendaries && special.Contains(s)) continue;
            if (FullyEvolvedOnly && !IsFinal(s)) continue;
            pool.Add(s);
        }
        return pool;
    }

    private bool IsUsable(int move) =>
        move > 0 && move < Config.Moves.Length && move != 165 && Config.Moves[move] != null &&
        Config.Moves[move].PP > 0 && !Legal.Z_Moves.Contains(move);

    private int PickSpecies(List<int> pool, int old)
    {
        if (SimilarStrength && old > 0 && old < Config.Personal.Table.Length && Config.Personal[old] != null)
        {
            int bst = Config.Personal[old].BST;
            for (int window = 40; window <= 160; window += 40)
            {
                var close = pool.Where(s => Math.Abs(Config.Personal[s].BST - bst) <= window).ToList();
                if (close.Count >= 8) return close[rnd.Next(close.Count)];
            }
        }
        return pool[rnd.Next(pool.Count)];
    }

    private int[] PickMoves(int species, PersonalInfo pi, bool physical)
    {
        var legal = Config.Learnsets[species].Moves.Where(IsUsable).Distinct().ToList();
        var chosen = new List<int>();
        var types = pi.Types;

        void Take(Func<Move, bool> filter)
        {
            if (chosen.Count >= 4) return;
            var options = legal.Where(m => !chosen.Contains(m) && filter(Config.Moves[m])).ToList();
            if (options.Count > 0) chosen.Add(options[rnd.Next(options.Count)]);
        }

        int wanted = physical ? 1 : 2; // move category: 1 physical, 2 special
        bool Good(Move m) => MoveInfoRandomizer.IsGoodDamaging(m);

        // One move of each of its own types, then coverage of other types, then anything it learns.
        foreach (int t in types.Distinct())
        {
            int before = chosen.Count;
            Take(m => Good(m) && m.Type == t && m.Category == wanted);
            if (chosen.Count == before) Take(m => Good(m) && m.Type == t);
        }
        Take(m => Good(m) && m.Category == wanted && !chosen.Any(c => Config.Moves[c].Type == m.Type));
        Take(m => m.Category == 0);
        while (chosen.Count < 4)
        {
            int before = chosen.Count;
            Take(m => Good(m));
            if (chosen.Count == before) Take(_ => true);
            if (chosen.Count == before) break;
        }

        while (chosen.Count < 4) chosen.Add(0);
        return [.. chosen];
    }

    private int PickItem(int species, PersonalInfo pi, int[] moves, bool physical)
    {
        bool allAttacks = moves.All(m => m != 0 && Config.Moves[m].Category != 0);
        var items = new List<int> { LifeOrb, FocusSash, Sitrus, Lum, ExpertBelt, WeaknessPolicy, Leftovers, physical ? MuscleBand : WiseGlasses, ScopeLens };
        if (allAttacks) items.AddRange([physical ? ChoiceBand : ChoiceSpecs, ChoiceScarf, AssaultVest]);
        if (pi.DEF + pi.SPD >= 180) items.AddRange([Leftovers, RockyHelmet]);
        if (pi.Types.Contains(3)) items.Add(BlackSludge); // Poison
        if (!IsFinal(species)) items.AddRange([Eviolite, Eviolite, Eviolite]);
        return items[rnd.Next(items.Count)];
    }

    /// <summary>Randomizes every non-empty set in place. Returns how many were changed.</summary>
    public int Execute(byte[][] sets)
    {
        if (Config.Personal == null || Config.Learnsets == null || Config.Moves == null) return 0;
        var pool = BuildPool();
        if (pool.Count == 0) return 0;

        int count = 0;
        for (int i = 0; i < sets.Length; i++)
        {
            if (sets[i] == null || sets[i].Length < 16) continue;
            var pk = new Maison7.Pokemon(sets[i]);
            if (pk.Species == 0) continue;

            int species = PickSpecies(pool, pk.Species);
            var pi = Config.Personal[species];
            bool physical = pi.ATK >= pi.SPA;
            var moves = PickMoves(species, pi, physical);
            bool fast = pi.SPE >= 70;

            pk.Species = (ushort)species;
            pk.Form = 0;
            for (int m = 0; m < 4; m++) pk.Moves[m] = (ushort)moves[m];
            // Jolly / Adamant for physical attackers, Timid / Modest for special ones.
            pk.Nature = (byte)(physical ? (fast ? 13 : 3) : (fast ? 10 : 15));
            pk.HP = !fast; pk.ATK = physical; pk.SPA = !physical; pk.SPE = fast; pk.DEF = false; pk.SPD = false;
            pk.Item = (ushort)PickItem(species, pi, moves, physical);

            sets[i] = pk.Write();
            count++;
        }
        return count;
    }
}
