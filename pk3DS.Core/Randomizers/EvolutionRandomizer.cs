using System;
using System.Collections.Generic;
using System.Linq;
using pk3DS.Core.Structures;

namespace pk3DS.Core.Randomizers;

public class EvolutionRandomizer : IRandomizer
{
    private readonly EvolutionSet[] Evolutions;
    private readonly GameConfig Config;

    public readonly SpeciesRandomizer Randomizer;
    public readonly FormRandomizer FormRandomizer;

    public EvolutionRandomizer(GameConfig config, EvolutionSet[] evolutions, SpeciesRandomizer speciesRand = null)
    {
        Config = config;
        Evolutions = evolutions;
        if (speciesRand != null)
        {
            Randomizer = speciesRand;
        }
        else
        {
            Randomizer = new SpeciesRandomizer(Config);
            Randomizer.Initialize();
        }
        FormRandomizer = new FormRandomizer(config);
    }

    // Evolution-only rules (null = leave things as the species randomizer / form randomizer already have them).
    public bool? SimilarStrength;
    public bool? SameTyping;
    public bool? ForceChange;
    public bool? LimitThreeStages;
    public bool? AllowAltFormes;

    public void Execute()
    {
        bool oldBst = Randomizer.rBST, oldType = Randomizer.rType, oldAlolan = FormRandomizer.AllowAlolanForm;
        if (SimilarStrength is { } bst) Randomizer.rBST = bst;
        if (SameTyping is { } typ) Randomizer.rType = typ;
        if (AllowAltFormes is { } alt) FormRandomizer.AllowAlolanForm = alt;
        try
        {
            for (var i = 0; i < Evolutions.Length; i++)
            {
                var evo = Evolutions[i];
                if (evo != null)
                    Randomize(evo, i);
            }
        }
        finally
        {
            // The species randomizer is shared with wild / trainer / static randomization.
            Randomizer.rBST = oldBst;
            Randomizer.rType = oldType;
            FormRandomizer.AllowAlolanForm = oldAlolan;
        }
    }

    public void ExecuteTrade()
    {
        for (var i = 0; i < Evolutions.Length; i++)
        {
            var evo = Evolutions[i];
            if (evo != null)
                Trade(evo, i);
        }
    }

    public void ExecuteMakeEvosEasier()
    {
        for (var i = 0; i < Evolutions.Length; i++)
        {
            var evo = Evolutions[i];
            if (evo != null)
                MakeEasier(evo);
        }
    }

    public void ExecuteRemoveTimeBased()
    {
        for (var i = 0; i < Evolutions.Length; i++)
        {
            var evo = Evolutions[i];
            if (evo != null)
                RemoveTimeBased(evo);
        }
    }

    public void ExecuteEvolveEveryLevel()
    {
        foreach (var evo in Evolutions)
        {
            if (evo != null)
                MakeEvolveEveryLevel(evo);
        }
    }

    private void Randomize(EvolutionSet evo, int i)
    {
        if (evo?.PossibleEvolutions == null) return;
        var evos = evo.PossibleEvolutions;
        int ancestors = LimitThreeStages == true ? CountAncestors(i, 0) : 0;
        foreach (EvolutionMethod v in evos)
        {
            if (v.Method > 0)
            {
                v.Species = PickTarget(i, v.Species, ancestors);
                v.Form = AllowAltFormes == false && v.Species is not (664 or 665 or 666) // Vivillon's form is not an "alternate forme"
                    ? 0
                    : FormRandomizer.GetRandomForme(v.Species);
            }
        }
    }

    private int PickTarget(int source, int original, int ancestors)
    {
        bool constrained = ForceChange == true || LimitThreeStages == true;
        int pick = original;
        for (int tries = 0; tries < (constrained ? 100 : 1); tries++)
        {
            pick = Randomizer.GetRandomSpecies(original, source);
            if (ForceChange == true && pick == original) continue;
            if (LimitThreeStages == true && !FitsThreeStages(source, pick, ancestors)) continue;
            return pick;
        }

        if (LimitThreeStages != true)
            return pick;

        // The random draws kept breaking the chain limit: any allowed species that fits, else keep the old target.
        foreach (int s in Randomizer.AllowedSpecies.OrderBy(_ => Util.Rand.Next()))
        {
            if (ForceChange == true && s == original) continue;
            if (FitsThreeStages(source, s, ancestors)) return s;
        }
        return original;
    }

    // source -> target must not join a chain longer than three stages (nor loop back on itself).
    private bool FitsThreeStages(int source, int target, int ancestors) =>
        target != source && target > 0 && ancestors + CountDescendants(target, 0) <= 1;

    private int CountDescendants(int species, int depth)
    {
        if (depth > 4 || species <= 0 || species >= Evolutions.Length || Evolutions[species]?.PossibleEvolutions == null) return 0;
        int best = 0;
        foreach (var v in Evolutions[species].PossibleEvolutions)
            if (v != null && v.Method > 0 && v.Species > 0 && v.Species != species)
                best = Math.Max(best, 1 + CountDescendants(v.Species, depth + 1));
        return best;
    }

    private int CountAncestors(int species, int depth)
    {
        if (depth > 4) return 0;
        int best = 0;
        int last = Math.Min(Evolutions.Length - 1, Config.MaxSpeciesID);
        for (int j = 1; j <= last; j++)
        {
            if (j == species || Evolutions[j]?.PossibleEvolutions == null) continue;
            if (Evolutions[j].PossibleEvolutions.Any(v => v != null && v.Method > 0 && v.Species == species))
                best = Math.Max(best, 1 + CountAncestors(j, depth + 1));
        }
        return best;
    }

    private void Trade(EvolutionSet evo, int i)
    {
        if (evo?.PossibleEvolutions == null) return;
        var evos = evo.PossibleEvolutions;
        foreach (EvolutionMethod v in evos)
        {
            if (Config.Generation == 6 && v.Method == 5) // Gen 6 uses Argument rather than Level
            {
                v.Argument = 30;
                v.Method = 4; // trade -> level up
            }
            else if (Config.Generation == 7 && v.Method == 5)
            {
                v.Level = 30;
                v.Method = 4; // trade -> level up
            }

            if (v.Method == 6) // trade with held item -> level up with held item
                v.Method = 19;

            if (v.Method == 7) // trade for opposite -> level up with party
            {
                if (i == 588)
                    v.Argument = 616; // Karrablast with Shelmet
                if (i == 616)
                    v.Argument = 588; // Shelmet with Karrablast
                v.Method = 22;
            }
        }
    }

    private void MakeEvolveEveryLevel(EvolutionSet evo)
    {
        if (evo?.PossibleEvolutions == null) return;
        var evos = evo.PossibleEvolutions;
        foreach (EvolutionMethod v in evos)
        {
            switch (Config.Generation)
            {
                case 6:
                    v.Argument = 1;
                    v.Method = 4;
                    v.Species = 1;
                    break;
                default:
                    v.Argument = 0;
                    v.Form = 0;
                    v.Level = 1;
                    v.Method = 4;
                    v.Species = 1; // will be randomized after
                    break;
            }
        }

        if (evos[1].Species != 0) // has other branched evolutions; remove them
        {
            for (int i = 1; i < evos.Length; i++)
                evos[i] = new EvolutionMethod();
        }
    }

    private void MakeEasier(EvolutionSet evo)
    {
        if (evo?.PossibleEvolutions == null) return;
        var evos = evo.PossibleEvolutions;
        foreach (EvolutionMethod v in evos)
        {
            if (v.Method == 0) continue;

            // Cap high level requirements to 36
            if (v.Method == 4)
            {
                if (Config.Generation == 6 && v.Argument > 36)
                    v.Argument = 36;
                else if (Config.Generation == 7 && v.Level > 36)
                    v.Level = 36;
            }

            // Convert high friendship / affection evolutions to level 25 level-up
            if (v.Method is 1 or 2 or 3 or 29)
            {
                v.Method = 4;
                if (Config.Generation == 6)
                {
                    v.Argument = 25;
                }
                else
                {
                    v.Level = 25;
                    v.Argument = 0;
                }
            }
        }
    }

    private void RemoveTimeBased(EvolutionSet evo)
    {
        if (evo?.PossibleEvolutions == null) return;
        var evos = evo.PossibleEvolutions;
        var toAdd = new System.Collections.Generic.List<EvolutionMethod>();

        foreach (EvolutionMethod v in evos)
        {
            if (v.Method == 0) continue;

            // Morning / Night friendship -> standard friendship
            if (v.Method is 2 or 3)
                v.Method = 1;

            // Held item with Day / Night: provide both Day (19) and Night (20) so it evolves 24/7 without bag soft-lock
            if (v.Method is 19 or 20)
            {
                int alternateMethod = v.Method == 19 ? 20 : 19;
                bool alreadyHasAlt = System.Linq.Enumerable.Any(evos, e => e != null && e.Method == alternateMethod && e.Argument == v.Argument && e.Species == v.Species);
                if (!alreadyHasAlt)
                {
                    toAdd.Add(new EvolutionMethod
                    {
                        Method = alternateMethod,
                        Argument = v.Argument,
                        Species = v.Species,
                        Form = v.Form,
                        Level = v.Level
                    });
                }
            }

            // Rockruff time-specific level-ups (Morning: 32, Night: 33, Dusk: 40) -> standard level-up
            if (v.Method is 32 or 33 or 40)
                v.Method = 4;

            // Version Daytime / Nighttime -> Version Any Time
            if (v.Method is 37 or 38)
                v.Method = 36;
        }

        foreach (var extra in toAdd)
        {
            int emptySlot = System.Array.FindIndex(evos, e => e == null || e.Method == 0);
            if (emptySlot >= 0)
                evos[emptySlot] = extra;
        }
    }
}