using System;
using System.Collections.Generic;
using System.Linq;
using pk3DS.Core.Structures;

namespace pk3DS.Core.Randomizers;

/// <summary>
/// Static encounters and Totem battles of Gen 7, following UPR-ZX: the species, forme, moves and level are
/// rewritten together, and the Totem Pokémon, their SOS allies and their auras have their own rules.
/// </summary>
public class StaticsRandomizer(GameConfig config, UniversalSettings settings)
{
    private const int Size = EncounterStatic7.SIZE;

    // Totem battles (the species the Static Encounter editor lists as totems).
    private static readonly int[] TotemSpecies = [20, 105, 735, 738, 743, 746, 752, 754, 758, 777, 778, 784];
    private static readonly int[] UltraBeasts = [793, 794, 795, 796, 797, 798, 799, 803, 804, 805, 806];

    // Solgaleo, Lunala, Necrozma: the story's own legendaries.
    private static readonly int[] MainGameLegendaries = [791, 792, 800];

    // Oran-type healing berries, for Totem held items (the first 15 berries: Cheri .. Iapapa).
    private const int FirstBerry = 149;
    private const int LastBerry = 163;

    public bool AnythingToDo =>
        settings.StaticsMode > 0 || settings.StaticsLevelModifierPercent != 0 ||
        settings.TotemMode > 0 || settings.TotemAllyMode > 0 || settings.TotemAuraMode > 0 ||
        settings.TotemRandomizeHeldItems || settings.TotemLevelModifierPercent != 0;

    public void Execute(SpeciesRandomizer rnd)
    {
        if (config.Generation != 7 || !AnythingToDo) return;

        var garc = config.GetGARCData("encounterstatic");
        if (garc?.Files == null || garc.Files.Length <= 1) return;

        // Uhuru: the game reads file 6 + difficulty mode, so 1,6,7,8 (Normal) and 9,10,11 (Hard) are all live.
        bool uhuru = config.Info is { TrainerBaseCount: > 0 } && garc.Files.Length >= 12;
        int[] targets = uhuru ? [1, 6, 7, 8, 9, 10, 11] : [1];
        var files = garc.Files; // the cached arrays: in-place writes reach Save()

        byte[] baseData = files[1];
        if (baseData == null || baseData.Length < Size) return;
        int count = baseData.Length / Size;

        EncounterStatic7 Read(byte[] data, int index) => new(data.AsSpan(index * Size, Size).ToArray());

        // Which records are totems, and which are the allies they call.
        var totems = new HashSet<int>();
        var allies = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            var e = Read(baseData, i);
            if (!TotemSpecies.Contains(e.Species)) continue;
            totems.Add(i);
            if (e.Ally1 > 0 && e.Ally1 - 1 < count) allies.Add(e.Ally1 - 1);
            if (e.Ally2 > 0 && e.Ally2 - 1 < count) allies.Add(e.Ally2 - 1);
        }
        allies.ExceptWith(totems);

        int max = config.MaxSpeciesID;
        var stats = config.Personal?.Table;
        int Bst(int s) => stats != null && s > 0 && s < stats.Length && stats[s] != null ? stats[s].BST : 0;

        // Every species the generation boxes allow, legendaries included: static encounters are mostly legendaries.
        var full = new SpeciesRandomizer(config)
        {
            G1 = settings.Gen1, G2 = settings.Gen2, G3 = settings.Gen3, G4 = settings.Gen4, G5 = settings.Gen5,
            G6 = settings.Gen6, G7 = settings.Gen7, G8 = settings.Gen8, G9 = settings.Gen9,
            L = true, E = true, Shedinja = settings.AllowShedinja,
        };
        full.Initialize();
        int[] fullPool = [.. full.AllowedSpecies.Where(s => s > 0 && s <= max)];
        if (fullPool.Length == 0) fullPool = [.. Enumerable.Range(1, max)];

        // Totems and their allies follow the user's own legendary / generation choices.
        int[] userPool = [.. (rnd?.AllowedSpecies is { Length: > 0 } a ? a : fullPool).Where(s => s > 0 && s <= max)];
        if (userPool.Length == 0) userPool = fullPool;

        var legendary = Legal.GetLegendaryAndMythicalSet(max);
        int ClassOf(int s) => UltraBeasts.Contains(s) ? 2 : legendary.Contains(s) ? 1 : 0;

        // Without-replacement pools, refilled when they run dry.
        var left = new Dictionary<string, List<int>>();
        int Draw(string key, IEnumerable<int> source)
        {
            if (!left.TryGetValue(key, out var list)) left[key] = list = [];
            if (list.Count == 0) list.AddRange(source);
            if (list.Count == 0) return 0;
            int j = (int)(Util.Random32() % (uint)list.Count);
            int s = list[j];
            list.RemoveAt(j);
            return s;
        }

        // Closest-strength pick, the way UPR-ZX does it: start within 10% and widen by 5% until three candidates exist.
        int PickByStrength(IEnumerable<int> source, int old, bool limit)
        {
            int cur = Bst(old);
            if (cur <= 0) return Draw("any", source);

            int[] pool = [.. source];
            int min = limit ? cur - (cur / 5) : cur - (cur / 10);
            int top = limit ? cur : cur + (cur / 10);
            var cand = new List<int>();
            for (int round = 0; round < 40 && (cand.Count == 0 || (cand.Count < 3 && round < 3)); round++)
            {
                foreach (int s in pool)
                {
                    int b = Bst(s);
                    if (b >= min && b <= top && s != old && !cand.Contains(s)) cand.Add(s);
                }
                min -= cur / 20;
                top += cur / 20;
            }
            return cand.Count == 0 ? old : cand[(int)(Util.Random32() % (uint)cand.Count)];
        }

        int PickStatic(int old)
        {
            switch (settings.StaticsMode)
            {
                case 1: // swap: legendaries for legendaries, Ultra Beasts for Ultra Beasts, the rest for the rest
                {
                    int cls = ClassOf(old);
                    var pool = fullPool.Where(s => ClassOf(s) == cls).ToArray();
                    int s = Draw("swap" + cls, pool.Length > 0 ? pool : fullPool);
                    return s > 0 ? s : old;
                }
                case 2:
                    return rnd != null ? rnd.GetRandomSpecies(old) : Draw("any", fullPool);
                default:
                {
                    bool mainGame = settings.LimitMainGameLegendaries && MainGameLegendaries.Contains(old);
                    if (settings.StaticsRandomize600BST && Bst(old) >= 600)
                        return Draw("any", fullPool);
                    return PickByStrength(fullPool, old, mainGame);
                }
            }
        }

        var formStatics = new FormRandomizer(config) { AllowMega = settings.StaticsAllowAltFormes, AllowAlolanForm = settings.StaticsAllowAltFormes };
        var formTotems = new FormRandomizer(config) { AllowMega = settings.TotemAllowAltFormes, AllowAlolanForm = settings.TotemAllowAltFormes };
        var moves = new LearnsetRandomizer(config, config.Learnsets);

        int ModLevel(int level, int percent) =>
            percent == 0 ? level : Math.Clamp((int)Math.Round(level * (1 + (percent / 100.0))), 1, 100);

        // One new species per record (decided from the Normal file) and written into every live copy; each file keeps its own level.
        void Write(int index, int species, int form, int levelPercent, int aura, int heldItem)
        {
            foreach (int f in targets)
            {
                byte[] data = files[f];
                if (data == null || (index + 1) * Size > data.Length) continue;

                var enc = Read(data, index);
                if (enc.Species <= 0 || enc.Species > max) continue;

                bool speciesChanged = species > 0 && species != enc.Species;
                if (speciesChanged)
                {
                    enc.Species = species;
                    enc.Form = form;
                    enc.Ability = 0;   // any
                    enc.Gender = 0;    // any: the old gender may not exist on the new species
                    enc.Nature = 0;
                }
                enc.Level = ModLevel(enc.Level, levelPercent);

                // A new species gets its own level-up moves; a Pokémon that only changed level keeps its set moves.
                if (speciesChanged)
                    enc.RelearnMoves = moves.GetCurrentMoves(enc.Species, enc.Form, enc.Level, 4);

                if (aura >= 0) enc.Aura = aura;
                if (heldItem >= 0) enc.HeldItem = heldItem;

                Array.Copy(enc.Data, 0, data, index * Size, Size);
            }
        }

        for (int i = 0; i < count; i++)
        {
            var e = Read(baseData, i);
            if (e.Species <= 0 || e.Species > max) continue;

            if (totems.Contains(i))
            {
                int species = 0, form = 0, aura = -1, held = -1;

                if (settings.TotemMode > 0)
                {
                    species = settings.TotemMode == 2 ? PickByStrength(userPool, e.Species, false) : Draw("totem", userPool);
                    if (species > 0) form = settings.TotemAllowAltFormes ? formTotems.GetRandomForme(species) : 0;
                }

                if (settings.TotemAuraMode > 0 && e.Aura > 0)
                    aura = NewAura(e.Aura, settings.TotemAuraMode == 2);

                if (settings.TotemRandomizeHeldItems && e.HeldItem != 0)
                    held = FirstBerry + (int)(Util.Random32() % (LastBerry - FirstBerry + 1));

                Write(i, species, form, settings.TotemLevelModifierPercent, aura, held);
            }
            else if (allies.Contains(i))
            {
                int species = 0, form = 0;
                if (settings.TotemAllyMode > 0)
                {
                    species = settings.TotemAllyMode == 2 ? PickByStrength(userPool, e.Species, false) : Draw("ally", userPool);
                    if (species > 0) form = settings.TotemAllowAltFormes ? formTotems.GetRandomForme(species) : 0;
                }
                Write(i, species, form, settings.TotemLevelModifierPercent, -1, -1);
            }
            else if (settings.StaticsMode > 0 || settings.StaticsLevelModifierPercent != 0)
            {
                int species = 0, form = 0;
                if (settings.StaticsMode > 0)
                {
                    species = PickStatic(e.Species);
                    if (species > 0) form = settings.StaticsAllowAltFormes ? formStatics.GetRandomForme(species) : 0;
                }
                Write(i, species, form, settings.StaticsLevelModifierPercent, -1, -1);
            }
        }

        garc.Save();
    }

    // Aura byte: 0 none, then three strengths (+1..+3) for Attack, Defense, Sp. Atk, Sp. Def, Speed and All.
    private static int NewAura(int old, bool sameStrength)
    {
        if (!sameStrength)
            return 1 + (int)(Util.Random32() % 18);

        int stat = ((old - 1) / 3) + 1;     // 1..5 single stat, 6 all
        int stages = ((old - 1) % 3) + 1;
        if (stat >= 6) return old;
        int newStat = 1 + (int)(Util.Random32() % 5);
        return ((newStat - 1) * 3) + stages;
    }
}
