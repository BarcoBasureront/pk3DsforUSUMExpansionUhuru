using System;
using System.Collections.Generic;
using System.IO;
using pk3DS.Core.Structures;
using pk3DS.Core.Structures.PersonalInfo;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using pk3DS.Core.CTR;
using pk3DS.Core.Randomizers.Competitive;

namespace pk3DS.Core.Randomizers;

public class UniversalRandomizer
{
    private readonly GameConfig Config;
    private readonly UniversalSettings Settings;
    public string RomFSPath { get; set; }

    private AbilityBanList AbilityBans { get; set; }

    private byte[] _codeBin;
    private string _codeBinPath;
    private bool _codeBinDirty;

    // TM expansion whose item data is written once its code.bin is (see SyncCodeBinToDisk / FlushCodeBin).
    private ushort[] _pendingTMItemIds;
    private ushort[] _pendingTMMoves;
    private int _pendingTMFirstSlot;

    public UniversalRandomizer(GameConfig config, UniversalSettings settings, string romfsPath = "")
    {
        Config = config;
        Settings = settings;
        RomFSPath = string.IsNullOrWhiteSpace(romfsPath) ? (config?.RomFS ?? "") : romfsPath;
        bool prevLogic = config != null && config.LogicInEnglish;
        if (config != null) config.LogicInEnglish = true;
        try { AbilityBans = new AbilityBanList(config?.GetText(TextName.AbilityNames), settings); }
        finally { if (config != null) config.LogicInEnglish = prevLogic; }
    }

    private bool EnsureCodeBin()
    {
        if (_codeBin != null) return true;
        _codeBinPath = pk3DS.Core.CTR.ExeFS.ResolveCodeBin(Config?.ExeFS);
        if (string.IsNullOrEmpty(_codeBinPath) || !File.Exists(_codeBinPath)) return false;
        if (pk3DS.Core.Modding.UhuruGuard.RefusalFor(_codeBinPath) != null) return false; // Uhuru: every step that patches code.bin is skipped
        _codeBin = File.ReadAllBytes(_codeBinPath);
        _codeBinDirty = false;
        return _codeBin != null && _codeBin.Length > 0;
    }

    private void SyncCodeBinToDisk()
    {
        if (_codeBin != null && _codeBinDirty && !string.IsNullOrEmpty(_codeBinPath) && pk3DS.Core.Modding.UhuruGuard.RefusalFor(_codeBinPath) == null)
        {
            File.WriteAllBytes(_codeBinPath, _codeBin);
            _codeBinDirty = false;
            WritePendingTMItems();
        }
    }

    private void WritePendingTMItems()
    {
        if (_pendingTMItemIds == null) return;
        try
        {
            pk3DS.Core.Modding.Research.ExpandedTMItems.WriteItemData(Config, _pendingTMItemIds, _pendingTMMoves, _pendingTMFirstSlot);
        }
        catch (Exception ex)
        {
            LastTMError = "TM item names/descriptions not written: " + ex.Message;
        }
        _pendingTMItemIds = null;
        _pendingTMMoves = null;
        _pendingTMFirstSlot = 0;
    }

    private void ReloadCodeBinFromDisk()
    {
        // Uhuru: no shared buffer, so the code.bin steps after a package install stay skipped (and say so) instead of
        // patching a buffer FlushCodeBin would drop.
        if (!string.IsNullOrEmpty(_codeBinPath) && File.Exists(_codeBinPath) && pk3DS.Core.Modding.UhuruGuard.RefusalFor(_codeBinPath) == null)
        {
            _codeBin = File.ReadAllBytes(_codeBinPath);
            _codeBinDirty = false;
        }
    }

    private void FlushCodeBin()
    {
        if (_codeBin != null && _codeBinDirty && !string.IsNullOrEmpty(_codeBinPath) && pk3DS.Core.Modding.UhuruGuard.RefusalFor(_codeBinPath) == null)
        {
            File.WriteAllBytes(_codeBinPath, _codeBin);
            WritePendingTMItems();
        }
        _codeBin = null;
        _codeBinDirty = false;
    }

    public void Execute(Action<string, int> progressCallback = null, Action<SpeciesRandomizer, FormRandomizer> wildRandomizerAction = null, Action<SpeciesRandomizer, FormRandomizer> staticsRandomizerAction = null)
    {
        bool prevLogic = Config.LogicInEnglish;
        Config.LogicInEnglish = true;
        try { ExecuteCore(progressCallback, wildRandomizerAction, staticsRandomizerAction); }
        finally { Config.LogicInEnglish = prevLogic; }
    }

    private void ExecuteCore(Action<string, int> progressCallback, Action<SpeciesRandomizer, FormRandomizer> wildRandomizerAction, Action<SpeciesRandomizer, FormRandomizer> staticsRandomizerAction)
    {
        // Per-run TM state: an error or pending item data from an earlier run must not be reported or written again.
        LastTMError = null;
        _pendingTMItemIds = null;
        _pendingTMMoves = null;
        _pendingTMFirstSlot = 0;

        // 1. Initialize Seed
        int seed = GenerateSeed(Settings.Seed);
        Util.ReseedRand(seed);
        progressCallback?.Invoke("Initializing RNG seed and pool filters...", 5);

        bool applyExpansionEvos = Config.MaxSpeciesID >= 1025;
        if (applyExpansionEvos)
        {
            int added = ExpansionPackEvolutions.ApplyAndSave(Config);
            if (added > 0)
                progressCallback?.Invoke($"Added {added} missing Expansion Pack evolution method(s).", 6);
        }

        // 2. Setup Species Pool (Supports Expansion Pack 808-1025!)
        var speciesRand = new SpeciesRandomizer(Config)
        {
            G1 = Settings.Gen1,
            G2 = Settings.Gen2,
            G3 = Settings.Gen3,
            G4 = Settings.Gen4,
            G5 = Settings.Gen5,
            G6 = Settings.Gen6,
            G7 = Settings.Gen7,
            G8 = Settings.Gen8,
            G9 = Settings.Gen9,

            L = Settings.AllowLegendaries,
            E = Settings.AllowMythicals,
            Shedinja = Settings.AllowShedinja,

            rBST = Settings.MatchBST,
            rType = Settings.MatchType,
            rEXP = Settings.MatchEXP
        };
        speciesRand.Initialize();
        speciesRand.GenerateGlobalMapping(Config.Evolutions);

        // 2a. Move data (before TMs, so the good-move filters see the new stats) (power / accuracy / PP / type / category)
        if (Settings.UpdateMovesToGen || Settings.RandomizeMovePower || Settings.RandomizeMoveAccuracy || Settings.RandomizeMovePP ||
            Settings.RandomizeMoveTypes || Settings.RandomizeMoveCategory)
        {
            progressCallback?.Invoke("Randomizing Move Data...", 54);
            RandomizeMoveData(progressCallback);
        }

        // 2b. TM move table. Settled before personal data so TM compatibility below is rolled against
        // the moves the TMs will actually teach ("prefer same type" needs their types). With TM moves
        // unchanged this only reads the vanilla table.
        EnsureCodeBin();
        ushort[] tmMoveListForInjection = null;
        // The MaxSpeciesID term is there so trainers get TM moves on Expansion and Uhuru ROMs; it only reads the table.
        if (Settings.TMHMMovesMode > 0 || Settings.CompetitiveRandomizer || Settings.ExpandTMs ||
            Config.MaxSpeciesID >= 1025 || Settings.TMHMCompatibilityMode == 1)
        {
            if (Settings.TMHMMovesMode > 0)
                progressCallback?.Invoke("Randomizing TM move table...", 15);
            tmMoveListForInjection = RandomizeTMMoveTable();
            if (Settings.TMHMMovesMode > 0 && pk3DS.Core.Modding.UhuruGuard.Active)
                progressCallback?.Invoke(tmMoveListForInjection == null
                    ? "WARNING: TM move randomization skipped on Uhuru: the TM table was not found, so trainers get no TM moves."
                    : LastTMError != null ? "WARNING: " + LastTMError : "TM moves randomized on Uhuru (only the TM table was written; Uhuru's own code was not touched).", 15);
        }

        FillMissingMoveDescriptions(tmMoveListForInjection);

        // 3. Personal Data (Base Stats, Abilities, Types, Catch Rates, Held Items, Egg Groups)
        if (Settings.BaseStatsMode > 0 || Settings.AbilitiesMode > 0 || Settings.TypesMode > 0 ||
            Settings.WildSetMinCatchRate || Settings.FieldItemsBanBadItems || Settings.TotemRandomizeHeldItems ||
            Settings.EnforceMaximumBST || Settings.NoEgregiousStats ||
            Settings.FastEggHatching || Settings.NoEVsFromPokemon ||
            Settings.ForceDualTypes ||
            // Read only inside this block, so selecting just these used to do nothing.
            Settings.WildRandomizeHeldItems || Settings.TMHMCompatibilityMode > 0 ||
            Settings.MoveTutorCompatibilityMode > 0 || Settings.FullHMCompatibility ||
            Settings.StandardizeExpCurves)
        {
            progressCallback?.Invoke("Randomizing Pokémon Traits (Base Stats, Abilities, Types)...", 20);

            var pRandomizer = new PersonalRandomizer(Config.Personal.Table, Config)
            {
                ModifyStats = Settings.BaseStatsMode == 2,
                ShuffleStats = Settings.BaseStatsMode == 1,
                PreserveBST = Settings.StatVariancePercent == 0,
                StatDeviation = Settings.StatVariancePercent,
                TypeCount = Math.Max(1, Config.GetText(pk3DS.Core.TextName.Types).Length),
                ModifyStatsFollowEvolutions = Settings.BaseStatsFollowEvolutions,
                ModifyStatsFollowMegas = Settings.BaseStatsFollowMegas,

                EnforceMinimumBST = Settings.EnforceMinimumBST,
                MinBST3Stage1 = Settings.MinBST3Stage1,
                MinBST3Stage2 = Settings.MinBST3Stage2,
                MinBST3Stage3 = Settings.MinBST3Stage3,
                MinBST2Stage1 = Settings.MinBST2Stage1,
                MinBST2Stage2 = Settings.MinBST2Stage2,
                MinBST1Stage = Settings.MinBST1Stage,
                MinBSTLegendary = Settings.MinBSTLegendary,

                EnforceMaximumBST = Settings.EnforceMaximumBST,
                MaxBST3Stage1 = Settings.MaxBST3Stage1,
                MaxBST3Stage2 = Settings.MaxBST3Stage2,
                MaxBST3Stage3 = Settings.MaxBST3Stage3,
                MaxBST2Stage1 = Settings.MaxBST2Stage1,
                MaxBST2Stage2 = Settings.MaxBST2Stage2,
                MaxBST1Stage = Settings.MaxBST1Stage,
                MaxBSTLegendary = Settings.MaxBSTLegendary,

                NoEgregiousStats = Settings.NoEgregiousStats,
                NoEgregiousStatsSingleCap = Settings.NoEgregiousStatsSingleCap,
                NoEgregiousStatsBSTCapRegular = Settings.NoEgregiousStatsBSTCapRegular,
                NoEgregiousStatsBSTCapLegendary = Settings.NoEgregiousStatsBSTCapLegendary,
                AvoidMinmaxing = Settings.AvoidMinmaxing,

                ModifyAbilities = Settings.AbilitiesMode > 0,
                AllowWonderGuard = Settings.AllowWonderGuard,
                BanList = AbilityBans,
                ModifyAbilitiesFollowEvolutions = Settings.AbilitiesFollowEvolutions,
                ModifyAbilitiesFollowMegas = Settings.AbilitiesFollowMegas,

                ModifyTypes = Settings.TypesMode > 0,
                SameTypeChance = Settings.TypesMode == 1 ? 75 : 50,
                ModifyTypesFollowEvolutions = Settings.TypesMode == 1,
                ModifyTypesFollowMegas = Settings.TypesFollowMegas,
                ForceDualTypes = Settings.ForceDualTypes,

                // "Minimum catch rate" is a floor, applied further down; re-rolling every species'
                // rate here first threw away the vanilla values it was meant to protect.
                ModifyCatchRate = false,
                ModifyHeldItems = Settings.WildRandomizeHeldItems,
                BanBadItems = Settings.WildBanBadItems,
                ModifyEggGroup = false,

                // Only with TM compatibility randomized: otherwise this re-propagated vanilla TMs down
                // evolution lines whenever any other trait was randomized.
                TMInheritance = Settings.TMFollowEvolutions && Settings.TMHMCompatibilityMode is 1 or 2,

                // Full HM compatibility is applied on its own below; it must not re-roll every TM.
                ModifyLearnsetTM = Settings.TMHMCompatibilityMode is 1 or 2,
                ModifyLearnsetHM = Settings.TMHMCompatibilityMode is 1 or 2,
                ModifyLearnsetSmartly = true,
                PreferSameTypeTMs = Settings.TMHMCompatibilityMode == 1,
                MoveIDsTMs = tmMoveListForInjection,
                ModifyLearnsetTypeTutors = Settings.MoveTutorCompatibilityMode is 1 or 2,
                ModifyLearnsetMoveTutors = Settings.MoveTutorCompatibilityMode is 1 or 2,

                MegaBSTSync = Settings.CompetitiveRandomizer || Settings.BaseStatsFollowMegas,
                UseCompetitiveAbilities = Settings.CompetitiveRandomizer
            };

            pRandomizer.Execute();
            pRandomizer.ApplyTypeInheritance();
            if (Settings.ForceDualTypes)
                pRandomizer.ApplyForceDualTypes(Config.Personal.Table);
            pRandomizer.ApplyStatInheritance();
            pRandomizer.ApplyAbilityInheritance();
            pRandomizer.SynchronizeCalyrexRiderTypes(Config.Personal.Table);

            if (pRandomizer.MegaBSTSync)
                pRandomizer.ApplyMegaBSTSync();

            if (Settings.ForceDualTypes)
                pRandomizer.ApplyForceDualTypes(Config.Personal.Table);

            // Runs absolute last so it smooths the final shape of every stat spread, Mega forms
            // included, without touching any Pokemon's total BST.
            pRandomizer.ApplyAvoidMinmaxing();

            if (Settings.StandardizeExpCurves)
                ApplyExpCurves(Config.Personal.Table);

            if (Settings.TMHMCompatibilityMode == 3)
                ApplyFullTMCompatibility(Config.Personal.Table);

            if (Settings.FullHMCompatibility)
                ApplyFullHMCompatibility(Config.Personal.Table);

            if (Settings.MoveTutorCompatibilityMode == 3)
                ApplyFullTutorCompatibility(Config.Personal.Table);

            if (Settings.WildSetMinCatchRate)
            {
                byte minCatch = (byte)(Settings.WildMinCatchRate * 50);
                for (int i = 1; i < Config.Personal.Table.Length; i++)
                    if (Config.Personal.Table[i].CatchRate < minCatch)
                        Config.Personal.Table[i].CatchRate = minCatch;
            }

            if (Settings.FastEggHatching)
            {
                // 1 is the floor the games treat as "hatches almost immediately"; 0 is not used by
                // any vanilla species and is not worth being the first to try.
                for (int i = 1; i < Config.Personal.Table.Length; i++)
                    Config.Personal.Table[i].HatchCycles = 1;
            }

            if (Settings.NoEVsFromPokemon)
            {
                for (int i = 1; i < Config.Personal.Table.Length; i++)
                {
                    var p = Config.Personal.Table[i];
                    p.EV_HP = p.EV_ATK = p.EV_DEF = p.EV_SPE = p.EV_SPA = p.EV_SPD = 0;
                }
            }

            // Write back to GARC (including the reconstructed Master Table for Gen 7 / Gen 6)
            var table = Config.Personal;
            int count = table.Table.Length;
            byte[][] allFiles = new byte[count + 1][];
            for (int i = 0; i < count; i++)
            {
                allFiles[i] = table.Table[i].Write();
            }

            allFiles[count] = (byte[])Config.GARCPersonal.Files[^1].Clone(); // keeps Uhuru's junk entries and tail
            pk3DS.Core.Modding.TMCompat.SyncMaster(allFiles);

            Config.GARCPersonal.Files = allFiles;
            Config.GARCPersonal.Save();
            Config.InitializePersonal();
        }

        if (Settings.EvolutionsMode > 0 || Settings.ChangeImpossibleEvos || Settings.MakeEvosEasier || Settings.RemoveTimeBasedEvos || applyExpansionEvos)
        {
            progressCallback?.Invoke("Randomizing Evolutions & Trade Fixes...", 40);

            var evolutionsBefore = EvolutionLog.Snapshot(Config.Evolutions);
            var eRandomizer = new EvolutionRandomizer(Config, Config.Evolutions, speciesRand);

            if (Settings.ChangeImpossibleEvos)
                eRandomizer.ExecuteTrade();

            if (Settings.MakeEvosEasier)
                eRandomizer.ExecuteMakeEvosEasier();

            if (Settings.RemoveTimeBasedEvos)
                eRandomizer.ExecuteRemoveTimeBased();

            // The evolution-only options (the general species randomizer's BST/type matching no longer decides these).
            eRandomizer.SimilarStrength = Settings.EvosSimilarStrength;
            eRandomizer.SameTyping = Settings.EvosSameTyping;
            eRandomizer.ForceChange = Settings.EvosForceChange;
            eRandomizer.AllowAltFormes = Settings.EvosAllowAltFormes;
            // Every-level mode makes every species evolve, so a three-stage limit cannot hold there.
            eRandomizer.LimitThreeStages = Settings.LimitEvosTo3Stages && Settings.EvolutionsMode == 1;

            if (Settings.EvolutionsMode == 2)
            {
                // Every-level sets each target to species 1 as a placeholder; randomizing right after
                // fills them in (as EvolutionEditor7 does). Without it everything evolves into Bulbasaur.
                eRandomizer.ExecuteEvolveEveryLevel();
                eRandomizer.Execute();
            }

            if (Settings.EvolutionsMode == 1)
                eRandomizer.Execute();

            var g = Config.GetGARCData("evolution");
            if (g != null)
            {
                for (int i = 0; i < Config.Evolutions.Length; i++)
                {
                    g.Files[i] = Config.Evolutions[i].Write();
                }
                g.Save();
            }

            try
            {
                string root = Path.GetDirectoryName((RomFSPath ?? "").TrimEnd('\\', '/'));
                if (!string.IsNullOrEmpty(root))
                {
                    string evoLogPath = EvolutionLog.Write(Config, evolutionsBefore, Path.Combine(root, "Evolutions_log.txt"),
                        "Evoluciones del juego tras aplicar las opciones del randomizer\n" +
                        $"Cambiar evoluciones imposibles: {(Settings.ChangeImpossibleEvos ? "sí" : "no")} | Hacer evoluciones más fáciles: {(Settings.MakeEvosEasier ? "sí" : "no")} | Quitar evoluciones por hora: {(Settings.RemoveTimeBasedEvos ? "sí" : "no")}");
                    progressCallback?.Invoke("Evolution list written: " + evoLogPath, 41);
                }
            }
            catch { }
        }

        // 5. Movesets / Learnsets
        if (Settings.MovesetsMode > 0 || Settings.GuaranteedLevel1Moves)
        {
            progressCallback?.Invoke("Randomizing Pokémon Movesets...", 55);

            const int Metronome = 118;
            if (Settings.MovesetsMode == 3)
            {
                // "Metronome Only": every species learns exactly Metronome, at level 1.
                foreach (var set in Config.Learnsets.Where(z => z != null))
                {
                    set.Moves = [Metronome];
                    set.Levels = [1];
                }
            }
            else if (Settings.MovesetsMode > 0)
            {
                var lRandomizer = new LearnsetRandomizer(Config, Config.Learnsets)
                {
                    STABPercent = Settings.MovesetsStabBias ? Math.Clamp(Settings.MovesetsStabPercent, 0, 100) : Settings.MovesetsMode == 1 ? 70 : 40,
                    STABFirst = true,
                    Learn4Level1 = Settings.GuaranteedLevel1Moves,
                    Level1Count = Settings.GuaranteedLevel1MovesCount,
                    OrderByPower = Settings.ReorderDamagingMoves,
                    ForceGoodDamaging = Settings.ForceGoodDamagingMoves,
                    GoodDamagingPercent = Settings.ForceGoodDamagingMovesPercent,
                    EvolutionMovesForAll = Settings.EvolutionMovesForAll,
                    BannedMoves = Settings.NoGameBreakingMoves ? new[] { 49, 82 } : [], // Sonic Boom, Dragon Rage
                    Expand = true,
                    ExpandTo = 25
                };
                lRandomizer.Execute();
            }
            else
            {
                // Movesets unchanged: "guaranteed level-1 moves" only moves the vanilla learnset's
                // first N entries to level 1. It used to run the full randomizer at 40% STAB.
                foreach (var set in Config.Learnsets.Where(z => z?.Levels != null))
                {
                    var levels = set.Levels;
                    for (int i = 0; i < Math.Min(Settings.GuaranteedLevel1MovesCount, levels.Length); i++)
                        levels[i] = 1;
                    set.Levels = levels;
                }
            }

            var g = Config.GARCLearnsets;
            if (g != null)
            {
                for (int i = 0; i < Config.Learnsets.Length; i++)
                {
                    g.Files[i] = Config.Learnsets[i].Write();
                }
                g.Save();
            }
        }

        // Load code.bin once before any feature that modifies it. Every writer below operates
        // on this shared buffer; a single flush at the end persists all changes atomically.
        EnsureCodeBin();

        ushort[][] tutorMoveListsForInjection = null;
        if (Settings.MoveTutorMovesMode > 0 || Settings.CompetitiveRandomizer)
        {
            if (Settings.MoveTutorMovesMode > 0)
                progressCallback?.Invoke("Randomizing Move Tutor Moves...", 67);
            var tutorRand = new TutorRandomizer(RomFSPath, Settings.MoveTutorMovesMode)
            {
                GoodMovePercent = Settings.TutorForcePercentGoodMoves ? Settings.TutorForcePercentGoodMovesValue : 0,
                IsGoodMove = m => Config.Moves != null && m > 0 && m < Config.Moves.Length && MoveInfoRandomizer.IsGoodDamaging(Config.Moves[m]),
            };
            var tutorMoveRand = new MoveRandomizer(Config);
            tutorMoveListsForInjection = tutorRand.Execute(Config.Info.MaxMoveID, tutorMoveRand, Config, Settings.CompetitiveRandomizer);
            if (tutorRand.UhuruReadOnly)
                progressCallback?.Invoke("WARNING: move tutor randomization skipped on Uhuru (Shop.cro is not patched); trainers use the existing tutor moves.", 67);
        }

        if (Settings.RandomizeTrainerNames || Settings.RandomizeTrainerClassNames)
            ShuffleTrainerText();

        // 5b. Starters (processed before trainers so RivalCarriesStarter has chosen starters)
        int[] chosenStarters = null;
        try
        {
            if (Settings.StartersMode > 0)
                progressCallback?.Invoke("Randomizing Starters...", 68);
            chosenStarters = RandomizeStarters(speciesRand);
            if (Settings.StartersMode > 0 && chosenStarters == null)
                progressCallback?.Invoke("WARNING: the starters could not be randomized" + (LastStarterError != null ? ": " + LastStarterError : "") + ".", 68);
        }
        catch (Exception ex)
        {
            progressCallback?.Invoke("WARNING: the starters could not be randomized: " + ex.Message, 68);
        }

        // 6. Trainers
        if (Settings.TrainerPokemonMode > 0 || Settings.TrainerLevelModifierPercent != 0 || Settings.UpgradeVanillaTrainers)
        {
            progressCallback?.Invoke("Randomizing Trainer Teams & Difficulty...", 70);

            var trdata = Config.GetGARCData("trdata");
            var trpoke = Config.GetGARCData("trpoke");
            var moveRand = new MoveRandomizer(Config);
            if (Settings.TrainerStabBias)
            {
                moveRand.rSTABCount = Math.Clamp((int)Math.Round(Settings.TrainerStabPercent * 4 / 100.0), 0, 4);
                moveRand.rSTAB = moveRand.rSTABCount > 0;
            }
            var teamGen = new Competitive.TeamGenerator();
            var buildEngine = new Competitive.CompetitiveBuildEngine(Config) { BanList = AbilityBans, Weights = Settings.Weights ?? new Competitive.CompetitiveWeights() };
            if (tmMoveListForInjection != null)
                buildEngine.Learnsets.InjectTMMoves(tmMoveListForInjection);
            if (tutorMoveListsForInjection != null)
                buildEngine.Learnsets.InjectTutorMoves(tutorMoveListsForInjection);
            string[] itemNames = Config.GetText(TextName.ItemNames);

            bool trainerAllowLegendaries = !Settings.TrainerDontUseLegendaries && Settings.AllowLegendaries;
            bool trainerAllowMythicals = !Settings.TrainerDontUseLegendaries && Settings.AllowMythicals;

            var trainerSpeciesRand = new SpeciesRandomizer(Config)
            {
                G1 = Settings.Gen1,
                G2 = Settings.Gen2,
                G3 = Settings.Gen3,
                G4 = Settings.Gen4,
                G5 = Settings.Gen5,
                G6 = Settings.Gen6,
                G7 = Settings.Gen7,
                G8 = Settings.Gen8,
                G9 = Settings.Gen9,

                L = trainerAllowLegendaries,
                E = trainerAllowMythicals,
                Shedinja = Settings.AllowShedinja,

                rBST = Settings.TrainerTrySimilarStrength,
                rType = Settings.MatchType,
                rEXP = Settings.MatchEXP
            };
            trainerSpeciesRand.Initialize();
            trainerSpeciesRand.GenerateGlobalMapping(Config.Evolutions);

            var legendarySet = Legal.GetLegendaryAndMythicalSet();
            var allowedLegendaries = trainerSpeciesRand.AllowedSpecies.Where(s => legendarySet.Contains(s)).ToList();

            Dictionary<string, List<int>> abilityToFinalSpecies = null;
            if (Settings.CompetitiveRandomizer)
            {
                abilityToFinalSpecies = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                string[] abilityNamesForIndex = Config.GetText(TextName.AbilityNames);
                int maxSpecForIndex = Config.MaxSpeciesID;
                for (int s = 1; s <= maxSpecForIndex; s++)
                {
                    int finalSpec = GetFinalEvolution(s);
                    if (!trainerAllowLegendaries && legendarySet.Contains(finalSpec)) continue;
                    var fpi = Config.Personal[finalSpec];
                    if (fpi?.Abilities == null) continue;
                    foreach (int abilId in fpi.Abilities)
                    {
                        if (abilId <= 0 || abilId >= abilityNamesForIndex.Length) continue;
                        string abilNameForIndex = abilityNamesForIndex[abilId];
                        if (string.IsNullOrEmpty(abilNameForIndex)) continue;
                        if (!abilityToFinalSpecies.TryGetValue(abilNameForIndex, out var list))
                            abilityToFinalSpecies[abilNameForIndex] = list = new List<int>();
                        if (!list.Contains(finalSpec)) list.Add(finalSpec);
                    }
                }
            }

            if (trdata != null && trpoke != null)
            {
                byte[][] trd = trdata.Files;
                byte[][] trp = trpoke.Files;

                if (Config.Generation == 7)
                {
                    // Uhuru (b > 0): trdata has 5 blocks, trpoke 7, index = block * b + id. One team per trainer:
                    // block 0 is randomized, every other block copies its species slot by slot (docs/uhuru/trainer-format.md).
                    int b = Config.Info.TrainerBaseCount;
                    // Only when species can change: a level-only run must keep Uhuru's own per-difficulty teams.
                    bool oneTeam = b > 0 && Settings.UhuruOneTeam && (Settings.TrainerPokemonMode > 0 || Settings.CompetitiveRandomizer);
                    HashSet<int> keepPwt = b > 0 && Settings.UhuruKeepPwtCast ? [.. TrainerBlocks.UhuruPwtTrainers] : null;
                    var baseTeams = new Dictionary<int, (int Species, int Form)[]>();
                    var megaZPlan = new Dictionary<int, (int Mega, int Z)>();
                    var dynaPlan = new Dictionary<int, (bool Dyna, bool Tera)>();
                    // Blocks that start out identical to block 0 (block 1 on every trainer): computed on the ORIGINAL
                    // arrays before the loop mutates anything, so they can reuse block 0's output as is.
                    bool[] sameAsBase = null;
                    if (oneTeam)
                    {
                        sameAsBase = new bool[trd.Length];
                        for (int k = b; k < trd.Length && k < trp.Length && k < TrainerBlocks.TrdataBlocks * b; k++)
                            sameAsBase[k] = trd[k].AsSpan().SequenceEqual(trd[k % b]) && trp[k].AsSpan().SequenceEqual(trp[k % b]);
                    }
                    // One team for every difficulty: block 0 picks the species for all of them, so "fully evolved from level N" must
                    // look at the highest level that slot has in ANY block (Spicy / Inferno), not only block 0's own level.
                    Dictionary<(int Id, int Slot), int> slotMaxLevel = null;
                    if (oneTeam && Settings.ForceFullyEvolvedAtLevel)
                    {
                        slotMaxLevel = new Dictionary<(int, int), int>();
                        for (int k = 0; k < trp.Length && k < TrainerBlocks.TrpokeBlocks * b; k++)
                        {
                            int baseId = k % b, count = TrainerBlocks.TeamCount(trp[k].Length);
                            for (int j = 0; j < count; j++)
                            {
                                int lv = trp[k][(j * TrainerPoke7.SIZE) + 0xE];
                                slotMaxLevel[(baseId, j)] = slotMaxLevel.TryGetValue((baseId, j), out int old) ? Math.Max(old, lv) : lv;
                            }
                        }
                    }
                    // Uhuru + level boost (+%): no Pokemon may end up above the highest level its slot has in ANY difficulty in the
                    // original data (the hardest difficulty is already at the level caps). Measured before anything is changed.
                    Dictionary<(int Id, int Slot), int> boostCapSlot = null;
                    Dictionary<int, int> boostCapTrainer = null;
                    if (b > 0 && Settings.TrainerLevelModifierPercent > 0)
                    {
                        boostCapSlot = new Dictionary<(int, int), int>();
                        boostCapTrainer = new Dictionary<int, int>();
                        for (int k = 0; k < trp.Length && k < TrainerBlocks.TrpokeBlocks * b; k++)
                        {
                            int baseId = k % b, count = TrainerBlocks.TeamCount(trp[k].Length);
                            for (int j = 0; j < count; j++)
                            {
                                int lv = trp[k][(j * TrainerPoke7.SIZE) + 0xE];
                                boostCapSlot[(baseId, j)] = boostCapSlot.TryGetValue((baseId, j), out int o1) ? Math.Max(o1, lv) : lv;
                                boostCapTrainer[baseId] = boostCapTrainer.TryGetValue(baseId, out int o2) ? Math.Max(o2, lv) : lv;
                            }
                        }
                    }
                    int loopEnd = b > 0 ? trp.Length : Math.Min(trd.Length, trp.Length);

                    for (int i = 1; i < loopEnd; i++)
                    {
                        if (trp[i].Length < 4) continue;
                        int id = TrainerBlocks.BaseId(i, b), blk = TrainerBlocks.Block(i, b);
                        // Extra trainers appended after block 6 have no base identity: id -1 matches no rival/boss/PWT list, block 0 = own team.
                        if (b > 0 && i >= TrainerBlocks.TrpokeBlocks * b) { id = -1; blk = 0; }
                        if (b > 0 && (id == 0 || (keepPwt != null && keepPwt.Contains(id)))) continue;
                        if (sameAsBase != null && i < sameAsBase.Length && sameAsBase[i])
                        {
                            trd[i] = trd[id];
                            trp[i] = trp[id];
                            continue;
                        }

                        // trpoke blocks 5/6 have no trdata record of their own: use block 3/4's (this run's output) with the team length.
                        bool ownRecord = b > 0 ? TrainerBlocks.TrdIndex(i, b) >= 0 : i < trd.Length;
                        TrainerData7 trainer;
                        int di = ownRecord && b > 0 ? TrainerBlocks.TrdIndex(i, b) : i;
                        if (ownRecord)
                            trainer = new TrainerData7(trd[di], trp[i]);
                        else
                        {
                            di = TrainerBlocks.TrdataBlockFor(blk) * b + id;
                            int n = TrainerBlocks.TeamCount(trp[i].Length);
                            var rec = (byte[])trd[di].Clone();
                            rec[3] = (byte)n;
                            trainer = new TrainerData7(rec, trp[i], n);
                        }
                        if (trainer.Pokemon == null || trainer.Pokemon.Count == 0) continue;

                        // Block 0's species for this trainer, when this is a later block (null = pick normally).
                        (int Species, int Form)[] forced = null;
                        if (oneTeam && blk > 0) baseTeams.TryGetValue(id, out forced);

                        if (Settings.BetterTrainerMovesets || Settings.CompetitiveRandomizer || Settings.MasterAIMode > 0)
                            trainer.Flag = true;

                        bool fullAI = Settings.CompetitiveRandomizer
                                   || Settings.MasterAIMode == 2
                                   || (Settings.MasterAIMode == 1 && TrainerTiers.Of(trainer, id) != TrainerTiers.Tier.Regular);

                        if (fullAI)
                        {
                            trainer.AI |= (int)(TrainerAI.Basic | TrainerAI.Strong | TrainerAI.Expert
                                              | TrainerAI.PokeChange | TrainerAI.UseItem);
                        }

                        bool shouldAddHeldItems = Settings.CompetitiveRandomizer || TrainerTiers.Pick(trainer, id,
                            Settings.AddHeldItemsBossTrainers, Settings.AddHeldItemsImportantTrainers, Settings.AddHeldItemsRegularTrainers);
                        int[] sensibleItems = [217, 229, 158, 270, 268, 297, 287, 275, 538, 540, 640, 269, 271, 272, 231, 232, 233, 234, 235];

                        bool isTutorialBattle = FirstRivalBattle.Matches(id, trainer);

                        // 1. Team Expansion FIRST so full team size is known
                        // Each tier only gets its own count (a ticked tier must not raise the others).
                        int addCount = TrainerTiers.Pick(trainer, id,
                            Settings.AddPokemonBossTrainers ? Settings.AddPokemonBossCount : 0,
                            Settings.AddPokemonImportantTrainers ? Settings.AddPokemonImportantCount : 0,
                            Settings.AddPokemonRegularTrainers ? Settings.AddPokemonRegularCount : 0);
                        if (isTutorialBattle) addCount = 0;

                        if (addCount > 0 && trainer.Pokemon.Count > 0 && trainer.Pokemon.Count < 6)
                        {
                            byte avgLevel = (byte)trainer.Pokemon.Average(p => p.Level);
                            int targetCount = Math.Min(6, trainer.Pokemon.Count + addCount);
                            while (trainer.Pokemon.Count < targetCount)
                            {
                                ushort extraSpecies = (ushort)trainerSpeciesRand.GetRandomSpecies(trainer.Pokemon[0].Species);
                                if ((Settings.ForceFullyEvolvedAtLevel && avgLevel >= Settings.ForceFullyEvolvedLevel) || Settings.CompetitiveRandomizer)
                                    extraSpecies = GetFinalEvolution(extraSpecies);
                                var newPk = new TrainerPoke7
                                {
                                    Species = extraSpecies,
                                    Level = avgLevel,
                                };
                                trainer.Pokemon.Add(newPk);
                            }
                            trainer.NumPokemon = trainer.Pokemon.Count;
                        }

                        // Apply Battle Style (e.g. Doubles) FIRST so team format & size are known to team builder
                        if (ownRecord) ApplyBattleStyle(trainer);
                        else if (trainer.Mode == BattleMode.Doubles && trainer.Pokemon.Count == 1)
                        {
                            // Blocks 5/6 follow the block 3/4 record's style (the game reads that one); only the missing partner is added.
                            trainer.Pokemon.Add(trainer.Pokemon[0].Clone());
                            trainer.NumPokemon = trainer.Pokemon.Count;
                        }
                        bool isDoubles = trainer.Mode == BattleMode.Doubles;
                        if (isDoubles) trainer.AI |= (int)TrainerAI.Doubles; // also the blocks that only copy the doubles mode

                        // 2. Generate Archetype & Roles for full team
                        var archetype = teamGen.GetRandomArchetype();
                        var roles = teamGen.GetRolesForArchetype(archetype, trainer.Pokemon.Count, isDoubles);
                        var archetypeSpec = teamGen.GetSpecification(archetype);
                        bool assignedMega = Settings.NoMegaEvolution;
                        bool assignedZCrystal = Settings.NoZMoves;
                        var teamAbilitiesCovered = new List<string>();

                        var teamTypesCovered = new HashSet<int>();

                        // Per-trainer bookkeeping for "avoid duplicates" and "force diverse types".
                        // Both reset for every trainer: they are about one team, not the whole game.
                        var placedSpecies = new HashSet<int>();
                        var teamTypes = new HashSet<int>();
                        var tier = TrainerTiers.Of(trainer, id);
                        bool isBoss = tier == TrainerTiers.Tier.Boss;
                        bool isImportant = tier == TrainerTiers.Tier.Important;
                        // Boss / Important / Regular each control their own trainers (the checkbox used to act as one switch).
                        bool tierWantsItems = Settings.CompetitiveRandomizer
                            || (isBoss ? Settings.AddHeldItemsBossTrainers : isImportant ? Settings.AddHeldItemsImportantTrainers : Settings.AddHeldItemsRegularTrainers);
                        bool forceDiverse = TrainerTiers.Pick(trainer, id,
                            Settings.TrainerDiverseTypesBoss,
                            Settings.TrainerDiverseTypesImportant,
                            Settings.TrainerDiverseTypesRegular);

                        int guaranteedBossLegendarySlot = -1;
                        if (trainerAllowLegendaries && allowedLegendaries.Count > 0 && isBoss)
                        {
                            bool rivalStarterOnLast = Settings.RivalCarriesStarter && chosenStarters != null && TryGetRivalStarter(id, out _);
                            if (trainer.Pokemon.Count >= 2)
                                guaranteedBossLegendarySlot = rivalStarterOnLast ? trainer.Pokemon.Count - 2 : trainer.Pokemon.Count - 1;
                            else if (trainer.Pokemon.Count == 1)
                                guaranteedBossLegendarySlot = rivalStarterOnLast ? -1 : 0;
                        }

                        int trainerTheme = -1;
                        if (TrainerThemes.UsesThemes(Settings.TrainerPokemonMode))
                        {
                            var speciesBefore = trainer.Pokemon.Select(p => p.Species).ToList();
                            trainerTheme = TrainerThemes.ThemeFor(
                                Config, Settings.TrainerPokemonMode, trainer, id, speciesBefore);
                        }

                        string[] abilityNames = Config.GetText(TextName.AbilityNames);
                        string[] moveNames = Config.GetText(TextName.MoveNames);

                        // 3. Process every Pokemon in the team
                        for (int pkIdx = 0; pkIdx < trainer.Pokemon.Count; pkIdx++)
                        {
                            var pk = trainer.Pokemon[pkIdx];
                            var role = (pkIdx < roles.Length) ? roles[pkIdx] : Competitive.CompetitiveRole.OffensiveSweeper;
                            int preMapSpecies = pk.Species;

                            int rivalStarterSlot = -1;
                            // A later block's slots already carry block 0's starter (its evolution stage too: that is the "same species" rule).
                            bool pinned = forced != null && pkIdx < forced.Length;
                            bool isRivalStarter = forced == null && Settings.RivalCarriesStarter && chosenStarters != null && chosenStarters.Length == 3 &&
                                                  pkIdx == trainer.Pokemon.Count - 1 && TryGetRivalStarter(id, out rivalStarterSlot);

                            bool isLegendarySlot = false;
                            if (trainerAllowLegendaries && allowedLegendaries.Count > 0 && !isRivalStarter)
                            {
                                bool isAce = (pkIdx == trainer.Pokemon.Count - 1);
                                if (isBoss)
                                {
                                    if (pkIdx == guaranteedBossLegendarySlot)
                                        isLegendarySlot = true;
                                    else
                                        isLegendarySlot = (Util.Rand.Next(100) < 35);
                                }
                                else if (isImportant)
                                {
                                    if (isAce)
                                        isLegendarySlot = (Util.Rand.Next(100) < 70);
                                    else
                                        isLegendarySlot = (Util.Rand.Next(100) < 20);
                                }
                            }

                            if (pinned)
                            {
                                pk.Species = (ushort)forced[pkIdx].Species;
                                pk.Form = forced[pkIdx].Form;
                            }
                            else
                            {
                                if (isRivalStarter)
                                {
                                    pk.Species = (ushort)GetEvolvedStarterForLevel(chosenStarters[rivalStarterSlot], pk.Level);
                                }
                                else if (Settings.TrainerPokemonMode > 0 || Settings.CompetitiveRandomizer)
                                {
                                    // Extra slots in a later block: re-pick (up to 20 times) until the base stat total reaches
                                    // the weakest Pokemon of block 0's team. The competitive reselect below may still override this.
                                    int floorBst = forced == null ? 0 : forced.Min(f => Config.Personal[f.Species]?.BST ?? 0);
                                    for (int tries = 0; ; tries++)
                                    {
                                        pk.Species = (ushort)PickTrainerSpecies(trainerSpeciesRand, pk.Species, trainerTheme, isLegendarySlot, allowedLegendaries);
                                        pk.Species = (ushort)RefineTrainerPick(
                                            trainerSpeciesRand, preMapSpecies, pk.Species, placedSpecies, teamTypes, forceDiverse, trainerTheme, isLegendarySlot, allowedLegendaries);
                                        if (forced == null || tries >= 20 || (Config.Personal[pk.Species]?.BST ?? 0) >= floorBst) break;
                                    }
                                }

                                // A new species must not inherit the old slot's form: Alolan Raticate (form 1)
                                // replaced by Charizard became form 1 = Mega Charizard X without a stone, and
                                // the stat lookups below read the base form anyway.
                                if (pk.Species != preMapSpecies)
                                    pk.Form = 0;
                            }

                            int requiredAbilityId = -1;
                            if (!pinned && Settings.CompetitiveRandomizer && archetypeSpec != null)
                            {
                                string[] abilityNamesForBias = Config.GetText(TextName.AbilityNames);
                                var wantedAbilityIds = new List<int>();
                                var wantedNames = new List<string>();
                                if (pkIdx == 0)
                                {
                                    if (!string.IsNullOrEmpty(archetypeSpec.RequiredLeadAbility))
                                        wantedNames.Add(archetypeSpec.RequiredLeadAbility);
                                    if (archetypeSpec.AlternateLeadAbilities?.Length > 0)
                                        wantedNames.AddRange(archetypeSpec.AlternateLeadAbilities);
                                }
                                else if (archetypeSpec.RequiredTeammateAbilities.Count > 0)
                                {
                                    string stillNeeded = archetypeSpec.RequiredTeammateAbilities.FirstOrDefault(
                                        a => !teamAbilitiesCovered.Any(c => c.Equals(a, StringComparison.OrdinalIgnoreCase)));
                                    if (stillNeeded != null) wantedNames.Add(stillNeeded);
                                }

                                foreach (string n in wantedNames)
                                {
                                    int abilId = Array.FindIndex(abilityNamesForBias, a => a.Equals(n, StringComparison.OrdinalIgnoreCase));
                                    if (abilId > 0) wantedAbilityIds.Add(abilId);
                                }

                                var typesStillNeeded = new HashSet<int>(archetypeSpec.RequiredTypes);
                                typesStillNeeded.ExceptWith(teamTypesCovered);

                                int winningSpecies = GetFinalEvolution(pk.Species);
                                bool foundWantedAbility = false;

                                if (wantedAbilityIds.Count > 0 && abilityToFinalSpecies != null)
                                {
                                    var shuffledWanted = wantedNames.OrderBy(_ => Util.Rand.Next()).ToList();
                                    foreach (string wanted in shuffledWanted)
                                    {
                                        if (!abilityToFinalSpecies.TryGetValue(wanted, out var matches) || matches.Count == 0)
                                            continue;

                                        var pick = matches
                                            .Where(s => Competitive.TeamGenerator.IsStatSuitableForRole(Config.Personal[s], role, archetypeSpec))
                                            .ToList();

                                        var unplaced = pick.Where(s => !placedSpecies.Contains(s)).ToList();
                                        if (unplaced.Count > 0) pick = unplaced;

                                        if (isLegendarySlot && allowedLegendaries.Count > 0)
                                        {
                                            var legPick = pick.Where(s => allowedLegendaries.Contains(s)).ToList();
                                            if (legPick.Count > 0) pick = legPick;
                                        }

                                        if (archetypeSpec.RequiredTypes.Count > 0 && typesStillNeeded.Count > 0)
                                        {
                                            var typed = pick
                                                .Where(s => Config.Personal[s]?.Types?.Any(typesStillNeeded.Contains) == true)
                                                .ToList();
                                            if (typed.Count > 0) pick = typed;
                                        }

                                        if (pick.Count == 0)
                                        {
                                            var unplacedMatches = matches.Where(s => !placedSpecies.Contains(s)).ToList();
                                            pick = unplacedMatches.Count > 0 ? unplacedMatches : matches;
                                        }

                                        winningSpecies = pick[Util.Rand.Next(pick.Count)];
                                        requiredAbilityId = Array.FindIndex(abilityNamesForBias, a => a.Equals(wanted, StringComparison.OrdinalIgnoreCase));
                                        foundWantedAbility = true;
                                        break;
                                    }
                                }

                                if (!foundWantedAbility)
                                {
                                    // Manifesto 0.6's retry budget; the default lives in CompetitiveRules, the live value in the weights file.
                                    int maxArchetypeFitAttempts = buildEngine.Weights.ConstrainedPickAttempts;
                                    int candidateSpecies = pk.Species;
                                    double bestScore = double.NegativeInfinity;
                                    int bestCandidate = GetFinalEvolution(candidateSpecies);

                                    var existingTeamTypes = trainer.Pokemon.Take(pkIdx)
                                        .Select(p => Config.Personal[p.Species]?.Types)
                                        .Where(t => t != null)
                                        .ToList();
                                    bool trickRoomTeam = archetype == Competitive.TeamArchetype.TrickRoom;
                                    var teamRoles = Competitive.CompetitiveBuildEngine.RolesOf(
                                        trainer.Pokemon.Take(pkIdx).SelectMany(p => p.Moves), moveNames, trickRoomTeam);

                                    for (int attempt = 0; attempt < maxArchetypeFitAttempts; attempt++)
                                    {
                                        int evaluatedSpecies = GetFinalEvolution(candidateSpecies);
                                        var candidatePI = Config.Personal[evaluatedSpecies];
                                        winningSpecies = evaluatedSpecies;

                                        if (placedSpecies.Contains(evaluatedSpecies) && attempt < maxArchetypeFitAttempts - 1)
                                        {
                                            goto NextAttempt;
                                        }

                                        if (wantedAbilityIds.Count > 0)
                                        {
                                            int matchAbilId = candidatePI?.Abilities?.FirstOrDefault(a => wantedAbilityIds.Contains(a)) ?? 0;
                                            if (matchAbilId > 0)
                                            {
                                                requiredAbilityId = matchAbilId;
                                                bestCandidate = evaluatedSpecies;
                                                break;
                                            }
                                        }
                                        else if (Competitive.TeamGenerator.IsStatSuitableForRole(candidatePI, role, archetypeSpec) &&
                                                 (typesStillNeeded.Count == 0 ||
                                                  candidatePI?.Types?.Any(typesStillNeeded.Contains) == true ||
                                                  attempt >= maxArchetypeFitAttempts / 2))
                                        {
                                            var candidateRoles = Competitive.CompetitiveBuildEngine.RolesOf(
                                                buildEngine.Learnsets.GetLegalMoves(evaluatedSpecies), moveNames, trickRoomTeam);
                                            double totalScore = Competitive.TeamSynergy.Score(
                                                candidatePI?.Types, candidateRoles, existingTeamTypes, teamRoles,
                                                Competitive.CompetitiveDatabase.CompetitiveThreeTypeCores, buildEngine.Weights);

                                            if (totalScore > bestScore)
                                            {
                                                bestScore = totalScore;
                                                bestCandidate = evaluatedSpecies;
                                            }
                                            // Good enough synergy is taken at once; otherwise keep the best seen
                                            if (totalScore >= buildEngine.Weights.SynergyAcceptScore || attempt >= maxArchetypeFitAttempts / 2)
                                            {
                                                winningSpecies = bestCandidate;
                                                break;
                                            }
                                        }

                                        NextAttempt:
                                        if (isLegendarySlot && allowedLegendaries.Count > 0)
                                        {
                                            candidateSpecies = allowedLegendaries[Util.Rand.Next(allowedLegendaries.Count)];
                                        }
                                        else
                                        {
                                            candidateSpecies = (Settings.TrainerPokemonMode == TrainerThemes.RandomEvenDistribution)
                                                ? trainerSpeciesRand.GetEvenDistributionSpecies()
                                                : trainerSpeciesRand.GetRandomSpecies(preMapSpecies);
                                        }
                                    }
                                    if (bestScore > double.NegativeInfinity)
                                        winningSpecies = bestCandidate;
                                }
                                pk.Species = (ushort)winningSpecies;
                            }

                            // The level boost goes first, so "fully evolved from level N" is judged on the level the Pokemon really ends up with.
                            if (Settings.TrainerLevelModifierPercent != 0)
                            {
                                int before = pk.Level;
                                int boosted = Math.Min(100, (int)Math.Max(1, pk.Level * (1 + (Settings.TrainerLevelModifierPercent / 100m))));
                                if (boostCapSlot != null && id >= 0)
                                {
                                    int cap = boostCapSlot.TryGetValue((id, pkIdx), out int cs) ? cs : (boostCapTrainer.TryGetValue(id, out int ct) ? ct : 100);
                                    boosted = Math.Min(boosted, Math.Max(cap, before));
                                }
                                pk.Level = (byte)boosted;
                            }

                            int evoLevel = pk.Level;
                            if (slotMaxLevel != null && blk == 0 && slotMaxLevel.TryGetValue((id, pkIdx), out int maxLv))
                                evoLevel = Math.Max(evoLevel, maxLv);
                            if (!pinned && ((Settings.ForceFullyEvolvedAtLevel && evoLevel >= Settings.ForceFullyEvolvedLevel) || Settings.CompetitiveRandomizer))
                                pk.Species = GetFinalEvolution(pk.Species);

                            if (Settings.TrainerRandomShiny)
                                pk.Shiny = (int)(Util.Random32() % 100) < 5;

                            // Balanced difficulty: nothing stronger than its level allows (see BalanceTrainerSpecies).
                            if (Settings.TrainerBalanced && !Settings.CompetitiveRandomizer && !pinned && !isRivalStarter && !isTutorialBattle)
                            {
                                int balanced = BalanceTrainerSpecies(trainerSpeciesRand, pk.Species, pk.Level, isBoss, trainerTheme, placedSpecies, legendarySet);
                                if (balanced != pk.Species)
                                {
                                    pk.Species = (ushort)balanced;
                                    pk.Form = 0;
                                }
                            }

                            var pi = Config.Personal[pk.Species];

                            if (Settings.CompetitiveRandomizer)
                            {
                                // If the archetype-fit search above locked in a required lead
                                // ability, force that exact slot; otherwise pick the best tier.
                                int forcedSlot = requiredAbilityId > 0 ? FindAbilitySlot(pi, requiredAbilityId) : 0;
                                pk.Ability = forcedSlot > 0 ? forcedSlot : buildEngine.ChooseCompetitiveAbilitySlot(pi, abilityNames);
                            }
                            string abilName = Competitive.CompetitiveBuildEngine.ResolveAbilityName(pi, pk.Ability, abilityNames);
                            if (Settings.CompetitiveRandomizer && !string.IsNullOrEmpty(abilName))
                                teamAbilitiesCovered.Add(abilName);
                            if (Settings.CompetitiveRandomizer && pi?.Types != null)
                                foreach (int t in pi.Types) teamTypesCovered.Add(t);

                            if (Settings.CompetitiveRandomizer)
                            {
                                role = Competitive.CompetitiveBuildEngine.AdaptRoleForPokemon(pi, role);
                                pk.Moves = buildEngine.BuildCompetitiveMoveset(pk.Species, role, pi, moveRand, abilName, archetype, Config.Moves, isDoubles: isDoubles, level: pk.Level, teamAbilities: teamAbilitiesCovered);
                                var (evs, nature) = buildEngine.BuildEVsAndNature(pi, role, pk.Moves, archetype == Competitive.TeamArchetype.TrickRoom, level: pk.Level);
                                pk.EVs = evs.Select(b => (int)b).ToArray();
                                pk.Nature = nature;

                                pk.IVs = buildEngine.BuildIvs(pi, role, pk.Moves, archetype == Competitive.TeamArchetype.TrickRoom, moveNames, Settings.TrainerFullIVs);

                                pk.Item = (int)buildEngine.AssignItem(pk.Species, pi, abilName, pk.Moves, role, itemNames, moveNames, Config.Moves, ref assignedMega, ref assignedZCrystal, archetype, teamAbilitiesCovered, isDoubles: isDoubles);

                                string heldItemName = pk.Item > 0 && pk.Item < itemNames.Length ? itemNames[pk.Item] : "";
                                if (Competitive.CompetitiveValidator.IsMegaStone(heldItemName) &&
                                    Competitive.CompetitiveDatabase.MegaStoneMap.TryGetValue(pk.Species, out var heldStones))
                                {
                                    int stoneIdx = Array.FindIndex(heldStones, s => GameNameComparer.Instance.Equals(s, heldItemName));
                                    var megaFormIdxs = Competitive.CompetitiveDatabase.GetMegaFormIndices(pk.Species, Config.Personal.Table);
                                    if (stoneIdx >= 0 && stoneIdx < megaFormIdxs.Length)
                                    {
                                        var megaPi = Config.Personal[megaFormIdxs[stoneIdx]];

                                        string megaAbilName = Competitive.CompetitiveBuildEngine.ResolveAbilityName(megaPi, 1, abilityNames);
                                        if (!string.IsNullOrEmpty(megaAbilName))
                                        {
                                            teamAbilitiesCovered.Remove(abilName);
                                            teamAbilitiesCovered.Add(megaAbilName);
                                            abilName = megaAbilName;
                                        }

                                        role = Competitive.CompetitiveBuildEngine.AdaptRoleForPokemon(megaPi, role, isMega: true);
                                        pk.Moves = buildEngine.BuildCompetitiveMoveset(pk.Species, role, megaPi, moveRand, abilName, archetype, Config.Moves, isDoubles: isDoubles, level: pk.Level, teamAbilities: teamAbilitiesCovered);
                                        var (megaEvs, megaNature) = buildEngine.BuildEVsAndNature(megaPi, role, pk.Moves, archetype == Competitive.TeamArchetype.TrickRoom, level: pk.Level);
                                        pk.EVs = megaEvs.Select(b => (int)b).ToArray();
                                        pk.Nature = megaNature;
                                        pi = megaPi;

                                        pk.IVs = buildEngine.BuildIvs(megaPi, role, pk.Moves, archetype == Competitive.TeamArchetype.TrickRoom, moveNames, Settings.TrainerFullIVs);
                                    }
                                }

                                Competitive.CompetitiveValidator.ValidateAndSanitize(
                                    pk, pi, abilName, role, itemNames,
                                    moveNames, Config.Moves, buildEngine.Learnsets, isDoubles: isDoubles);
                            }
                            else
                            {
                                // A slot the user didn't change keeps its vanilla build unless they opted in:
                                // "Trainer level +20%" alone used to rewrite gym leaders' items and moves.
                                bool slotChanged = pk.Species != preMapSpecies;
                                bool upgrade = slotChanged || Settings.UpgradeVanillaTrainers;
                                if (Settings.BetterTrainerMovesets && upgrade)
                                    pk.Moves = LevelAppropriateMoves(pk.Species, pk.Form, pk.Level) ?? moveRand.GetRandomMoveset(pk.Species);
                                if (shouldAddHeldItems && tierWantsItems && (pk.Item == 0 || Settings.WildRandomizeHeldItems))
                                {
                                    // "Highest Level Only": only the team's top-level Pokemon gets an item.
                                    if (!Settings.HeldItemsHighestLevelOnly || pk.Level >= trainer.Pokemon.Max(p => p.Level))
                                    {
                                        int[] itemPool = Settings.HeldItemsSensibleOnly ? sensibleItems
                                            : Settings.HeldItemsConsumableOnly ? ConsumableHeldItems
                                            : AllHeldItems;
                                        pk.Item = itemPool[Util.Random32() % itemPool.Length];
                                    }
                                    upgrade = true;
                                }

                                if (upgrade)
                                    Competitive.CompetitiveValidator.ValidateAndSanitize(
                                        pk, pi, abilName, role, itemNames,
                                        Config.GetText(TextName.MoveNames), Config.Moves, buildEngine.Learnsets, isDoubles: isDoubles);
                            }

                            // The validation above may swap in any move the Pokemon can ever learn, so "Level-Based Movesets" is
                            // limited to the level-up moves it already has at this level once more, after it.
                            bool betterMovesSlot = Settings.BetterTrainerMovesets && !Settings.CompetitiveRandomizer && trainer.Flag
                                                   && (pk.Species != preMapSpecies || Settings.UpgradeVanillaTrainers);
                            if (betterMovesSlot)
                                ConstrainMovesToLevel(pk);

                            if (Settings.TrainerBalancedMoves && !Settings.CompetitiveRandomizer)
                            {
                                var levelMoves = betterMovesSlot ? LevelLearnableMoves(pk.Species, pk.Form, pk.Level) : null;
                                CapTrainerMoves(pk, levelMoves is { Count: > 0 } ? levelMoves : buildEngine.Learnsets.GetLegalMoves(pk.Species));
                            }

                            // Recorded at the end, using whatever the slot finally settled on - the
                            // competitive path above can still change it after the initial pick.
                            placedSpecies.Add(pk.Species);
                            foreach (int t in TypeRestrictions.TypesOf(Config, pk.Species))
                                teamTypes.Add(t);

                            // Rom Nueva + passives were chosen for the old species, so a re-rolled slot starts with none. A slot the
                            // run kept keeps its passives (the record is edited in place), and Pokémon added above start with none.
                            // Passives are not randomized themselves (follow-up F3).
                            if (pk3DS.Core.Modding.PassiveGuard.Enabled && pk.Species != preMapSpecies)
                                pk.Passives = [0, 0, 0];
                        }

                        // Ensure Mega Stone and/or Z-Crystal on competitive / boss teams if not assigned yet
                        if (Settings.CompetitiveRandomizer && trainer.Pokemon.Count >= 2)
                        {
                            if (!assignedMega)
                            {
                                int megaIdx = trainer.Pokemon.FindIndex(p => Competitive.CompetitiveDatabase.MegaStoneMap.ContainsKey(p.Species));
                                if (megaIdx >= 0)
                                {
                                    var megaPk = trainer.Pokemon[megaIdx];
                                    ushort megaItem = buildEngine.TryAssignMegaStone(megaPk.Species, itemNames, ref assignedMega);
                                    if (megaItem > 0)
                                    {
                                        megaPk.Item = megaItem;
                                        string heldItemName = itemNames.ElementAtOrDefault(megaItem) ?? "";
                                        if (Competitive.CompetitiveDatabase.MegaStoneMap.TryGetValue(megaPk.Species, out var heldStones))
                                        {
                                            int stoneIdx = Array.FindIndex(heldStones, s => GameNameComparer.Instance.Equals(s, heldItemName));
                                            var megaFormIdxs = Competitive.CompetitiveDatabase.GetMegaFormIndices(megaPk.Species, Config.Personal.Table);
                                            if (stoneIdx >= 0 && stoneIdx < megaFormIdxs.Length)
                                            {
                                                var megaPi = Config.Personal[megaFormIdxs[stoneIdx]];
                                                string megaAbilName = Competitive.CompetitiveBuildEngine.ResolveAbilityName(megaPi, 1, abilityNames);
                                                var adaptedMegaRole = Competitive.CompetitiveBuildEngine.AdaptRoleForPokemon(megaPi, roles[megaIdx], isMega: true);
                                                megaPk.Moves = buildEngine.BuildCompetitiveMoveset(megaPk.Species, adaptedMegaRole, megaPi, moveRand, megaAbilName, archetype, Config.Moves, isDoubles: isDoubles, level: megaPk.Level, teamAbilities: teamAbilitiesCovered);
                                                var (megaEvs, megaNature) = buildEngine.BuildEVsAndNature(megaPi, adaptedMegaRole, megaPk.Moves, archetype == Competitive.TeamArchetype.TrickRoom, level: megaPk.Level);
                                                megaPk.EVs = megaEvs.Select(b => (int)b).ToArray();
                                                megaPk.Nature = megaNature;

                                                megaPk.IVs = buildEngine.BuildIvs(megaPi, adaptedMegaRole, megaPk.Moves, archetype == Competitive.TeamArchetype.TrickRoom, moveNames, Settings.TrainerFullIVs);

                                                Competitive.CompetitiveValidator.ValidateAndSanitize(
                                                    megaPk, megaPi, megaAbilName, adaptedMegaRole, itemNames,
                                                    moveNames, Config.Moves, buildEngine.Learnsets, isDoubles: isDoubles);
                                            }
                                        }
                                    }
                                }
                            }

                            if (!assignedZCrystal && Config.Generation == 7)
                            {
                                var zPk = trainer.Pokemon.FirstOrDefault(p => p.Item == 0);
                                if (zPk != null)
                                {
                                    int zIdx = trainer.Pokemon.IndexOf(zPk);
                                    var zpi = Config.Personal[zPk.Species];
                                    ushort zItem = buildEngine.TryAssignZCrystal(zPk.Species, zpi, zPk.Moves, itemNames, moveNames, Config.Moves, ref assignedZCrystal);
                                    if (zItem > 0)
                                    {
                                        zPk.Item = zItem;
                                        string zAbilName = (zIdx >= 0 && zIdx < roles.Length) ? Competitive.CompetitiveBuildEngine.ResolveAbilityName(zpi, zPk.Ability, abilityNames) : "";
                                        Competitive.CompetitiveValidator.ValidateAndSanitize(
                                            zPk, zpi, zAbilName, (zIdx >= 0 && zIdx < roles.Length) ? roles[zIdx] : CompetitiveRole.OffensiveSweeper,
                                            itemNames, moveNames, Config.Moves, buildEngine.Learnsets, isDoubles: isDoubles);
                                    }
                                }
                            }
                        }

                        if (Settings.CompetitiveRandomizer)
                        {
                            var teamPIs = trainer.Pokemon.Select(p => Config.Personal[p.Species]).ToArray();
                            Competitive.CompetitiveValidator.ValidateTeam(
                                trainer.Pokemon.ToArray(),
                                teamPIs,
                                teamAbilitiesCovered.ToArray(),
                                roles,
                                itemNames,
                                moveNames,
                                Config.Moves,
                                archetype,
                                buildEngine.Learnsets,
                                isDoubles: isDoubles);
                        }

                        if (Settings.TrainerDynaTera && ownRecord && !isTutorialBattle && trainer.Pokemon.Count > 0 && (id > 0 || b <= 0))
                            ApplyTrainerDynaTera(trainer, tier, id, oneTeam && blk > 0, dynaPlan);

                        if (Settings.TrainerMegaZ && !isTutorialBattle && trainer.Pokemon.Count > 0 && (id > 0 || b <= 0))
                            ApplyTrainerMegaZ(trainer, tier, id, oneTeam && blk > 0, megaZPlan, moveRand, buildEngine, trainerSpeciesRand, ref assignedMega, ref assignedZCrystal);

                        if ((Settings.TrainerAllowAltFormes || Settings.TrainerPermaMega) && !isTutorialBattle && trainer.Pokemon.Count > 0 && (id > 0 || b <= 0))
                            ApplyTrainerAltFormes(trainer, forced,
                                Settings.RivalCarriesStarter && chosenStarters != null && TryGetRivalStarter(id, out _));

                        if (isTutorialBattle) FirstRivalBattle.Enforce(trainer);

                        if (oneTeam && blk == 0)
                            baseTeams[id] = trainer.Pokemon.Select(p => (p.Species, p.Form)).ToArray();

                        if (!ownRecord && trainer.Pokemon.Count > 0)
                            trainer.Pokemon[0].Friendship = TrainerBlocks.TeamSizeOverride(trainer.Pokemon.Count, trd[di][3]);

                        trainer.Write(out byte[] outTrData, out byte[] outTrPoke);
                        if (ownRecord) trd[di] = outTrData; // blocks 5/6 never write a trdata record: they share block 3/4's
                        trp[i] = outTrPoke;
                    }
                }
                else if (Config.Generation == 6)
                {
                    for (int i = 1; i < trd.Length && i < trp.Length; i++)
                    {
                        if (trp[i].Length < 4) continue;
                        var trainer = new TrainerData6(trd[i], trp[i], Config.ORAS);
                        if (trainer.Team == null || trainer.Team.Length == 0) continue;

                        foreach (var pk in trainer.Team)
                        {
                            if (pk == null) continue;
                            if (Settings.TrainerPokemonMode > 0 || Settings.CompetitiveRandomizer)
                                pk.Species = (ushort)trainerSpeciesRand.GetMappedSpecies(pk.Species);

                            if ((Settings.ForceFullyEvolvedAtLevel && pk.Level >= Settings.ForceFullyEvolvedLevel) || Settings.CompetitiveRandomizer)
                                pk.Species = GetFinalEvolution(pk.Species);

                            if (Settings.TrainerLevelModifierPercent != 0)
                                pk.Level = (ushort)Math.Min(100, (int)Math.Max(1, pk.Level * (1 + (Settings.TrainerLevelModifierPercent / 100m))));

                            if (Settings.BetterTrainerMovesets)
                            {
                                int[] moves = moveRand.GetRandomMoveset(pk.Species);
                                pk.Moves[0] = (ushort)moves[0];
                                pk.Moves[1] = (ushort)moves[1];
                                pk.Moves[2] = (ushort)moves[2];
                                pk.Moves[3] = (ushort)moves[3];
                            }
                        }

                        // Team Expansion
                        int addCount = 0;
                        if (Settings.AddPokemonBossTrainers) addCount = Math.Max(addCount, Settings.AddPokemonBossCount);
                        if (Settings.AddPokemonImportantTrainers) addCount = Math.Max(addCount, Settings.AddPokemonImportantCount);
                        if (Settings.AddPokemonRegularTrainers) addCount = Math.Max(addCount, Settings.AddPokemonRegularCount);

                        if (addCount > 0 && trainer.Team.Length > 0 && trainer.Team.Length < 6)
                        {
                            ushort avgLevel = (ushort)trainer.Team.Where(p => p != null).Average(p => p.Level);
                            var teamList = trainer.Team.Where(p => p != null).ToList();
                            int targetCount = Math.Min(6, teamList.Count + addCount);
                            while (teamList.Count < targetCount)
                            {
                                ushort extraSpecies = (ushort)trainerSpeciesRand.GetRandomSpecies(teamList[0].Species);
                                if ((Settings.ForceFullyEvolvedAtLevel && avgLevel >= Settings.ForceFullyEvolvedLevel) || Settings.CompetitiveRandomizer)
                                    extraSpecies = GetFinalEvolution(extraSpecies);
                                var newPk = new TrainerData6.Pokemon(new byte[trainer.Team[0].Write(trainer.Item, trainer.Moves).Length], trainer.Item, trainer.Moves)
                                {
                                    Species = extraSpecies,
                                    Level = avgLevel
                                };
                                if (Settings.BetterTrainerMovesets)
                                {
                                    int[] moves = moveRand.GetRandomMoveset(extraSpecies);
                                    newPk.Moves[0] = (ushort)moves[0];
                                    newPk.Moves[1] = (ushort)moves[1];
                                    newPk.Moves[2] = (ushort)moves[2];
                                    newPk.Moves[3] = (ushort)moves[3];
                                }
                                teamList.Add(newPk);
                            }
                            trainer.Team = teamList.ToArray();
                            trainer.NumPokemon = (byte)trainer.Team.Length;
                        }

                        trd[i] = trainer.Write();
                        trp[i] = trainer.WriteTeam();
                    }
                }

                trdata.Save();
                trpoke.Save();
            }
        }

        // 6b. Uhuru: shuffle the PWT pool (script 217). The trainer set is unchanged, so "Keep PWT cast" stays right.
        if (Settings.UhuruShufflePwtPool && Config.Info.TrainerBaseCount > 0)
        {
            progressCallback?.Invoke("Shuffling the PWT pool...", 80);
            string pwtResult = ShufflePwtPool();
            if (!string.IsNullOrEmpty(pwtResult))
                progressCallback?.Invoke(pwtResult, 80);
        }

        // 7. Wild Encounters
        if (Settings.WildPokemonMode > 0 && wildRandomizerAction != null)
        {
            progressCallback?.Invoke("Randomizing Wild Encounters...", 85);
            var formRand = new FormRandomizer(Config)
            {
                AllowMega = Settings.WildAllowAltFormes,
                AllowAlolanForm = Settings.WildAllowAltFormes
            };
            wildRandomizerAction.Invoke(speciesRand, formRand);
        }

        // 8. Static Encounters
        if (staticsRandomizerAction != null && new StaticsRandomizer(Config, Settings).AnythingToDo)
        {
            progressCallback?.Invoke("Randomizing Static Encounters...", 88);
            var formRand = new FormRandomizer(Config)
            {
                AllowMega = Settings.StaticsAllowAltFormes,
                AllowAlolanForm = Settings.StaticsAllowAltFormes
            };
            staticsRandomizerAction.Invoke(speciesRand, formRand);
        }

        if (Settings.SpecialShopsMode > 0 || Settings.RandomizeAllShops)
        {
            progressCallback?.Invoke("Randomizing Special Shops & Poké Marts...", 95);

            var martRand = new MartRandomizer(RomFSPath, Settings.SpecialShopsMode, Settings.ShopBanBadItems, Settings.RandomizeAllShops);
            martRand.ItemPool = MartRandomizer.FilterShopPool(MartRandomizer.BuildItemPool(Config, Config.Info.MaxItemID, Settings.ShopBanBadItems, Settings.ShopBanRegularItems, Settings.ShopBanOverpoweredItems), Config);
            martRand.GuaranteeEvolutionItems = Settings.GuaranteeEvolutionItems;
            martRand.GuaranteeXItems = Settings.GuaranteeXItems;
            martRand.ItemNames = Config.GetText(TextName.ItemNames);
            if (Settings.CompetitiveRandomizer || Settings.RandomizeAllShops || pk3DS.Core.Modding.UhuruGuard.Active) // Uhuru: the shop table is read from the CRO's own relocations, not guessed from vanilla offsets
            {
                // Only Competitive mode restocks the regular Poke Mart; on Uhuru, "Randomize All Shops" still includes its own mart.
                martRand.LeaveMainMart = !Settings.CompetitiveRandomizer && !(pk3DS.Core.Modding.UhuruGuard.Active && Settings.RandomizeAllShops);
                martRand.ExecuteCompetitive(Config.Info.MaxItemID, Config);

                // Expansion failing is not fatal - the shops are still filled - but it changes what
                // was asked for, so it is said out loud rather than left to be noticed in game.
                if (!string.IsNullOrEmpty(MartRandomizer.ExpansionSkipped))
                    progressCallback?.Invoke("WARNING: " + MartRandomizer.ExpansionSkipped, 95);
            }
            else if (!martRand.ExecuteInPlace(Config.Info.MaxItemID))
            {
                // The shop table could not be read from the CRO itself; try the old vanilla-signature search.
                string why = MartRandomizer.InPlaceNote;
                martRand.Execute(Config.Info.MaxItemID);
                if (!string.IsNullOrEmpty(why))
                    progressCallback?.Invoke("WARNING: Special Shops: " + why + ". The older method was tried instead; if the shops did not change, they could not be located.", 95);
            }

            if (!string.IsNullOrEmpty(MartRandomizer.GuaranteeNote))
                progressCallback?.Invoke("WARNING: " + MartRandomizer.GuaranteeNote, 95);
        }

        // 9a0. Balanced shop prices (before the cheap Rare Candy, which then keeps its own price)
        if (Settings.BalanceShopItemPrices)
        {
            progressCallback?.Invoke("Balancing item prices...", 92);
            string priceResult = ApplyBalancedPrices();
            if (!string.IsNullOrEmpty(priceResult))
                progressCallback?.Invoke(priceResult, 92);
        }

        // 9a1. Cheap Rare Candies
        if (Settings.CheapRareCandies)
        {
            progressCallback?.Invoke("Making Rare Candies cheap and stocking them...", 93);
            string candyResult = ApplyCheapRareCandies();
            if (!string.IsNullOrEmpty(candyResult))
                progressCallback?.Invoke(candyResult, 93);
        }

        // 9a2. Level caps
        if (Settings.EnableLevelCaps)
        {
            progressCallback?.Invoke("Installing Level Caps...", 94);
            string capResult = InstallLevelCaps();
            if (!string.IsNullOrEmpty(capResult))
                progressCallback?.Invoke(capResult, 94);
        }

        // 9a2b. Research Center recipes the user asked for
        if (Settings.InstallPatches is { Count: > 0 })
        {
            SyncCodeBinToDisk();
            progressCallback?.Invoke("Installing selected patches...", 94);
            foreach (string line in InstallSelectedRecipes())
                progressCallback?.Invoke(line, 94);
            ReloadCodeBinFromDisk();
        }

        // 9a2c. Custom EXP Multiplier
        if (Settings.CustomExpMultiplier && Settings.ExpMultiplier >= 1)
        {
            progressCallback?.Invoke($"Applying {Settings.ExpMultiplier}x EXP Multiplier patch...", 94);
            var expLog = new List<string>();
            ApplyExpMultiplierShared(Settings.ExpMultiplier, expLog);
            foreach (string line in expLog)
                progressCallback?.Invoke(line, 94);
        }

        // 9a3. Type effectiveness chart
        if (Settings.TypeEffectivenessMode > 0)
        {
            progressCallback?.Invoke("Rewriting the type effectiveness chart...", 94);
            string typeResult = InstallTypeEffectiveness();
            if (!string.IsNullOrEmpty(typeResult))
                progressCallback?.Invoke(typeResult, 94);
        }

        // Flush the shared code.bin buffer. Every feature above operated on the same in-memory
        // copy; this single write persists all of their changes without any stomping.
        FlushCodeBin();
        // A TM error from the TM step, or from the item-data write in SyncCodeBinToDisk or the flush. Reported once, here.
        if (LastTMError != null) progressCallback?.Invoke("WARNING: " + LastTMError, 94);

        // 9b. Starters (already processed before trainers)

        // 9c. In-game trades
        if (Settings.TradesMode > 0)
        {
            progressCallback?.Invoke("Randomizing In-Game Trades...", 93);
            RandomizeTrades(speciesRand);
        }

        // 9d. Overworld Field Items
        if (Settings.FieldItemsMode > 0)
        {
            progressCallback?.Invoke("Randomizing Overworld Field Items...", 95);
            RandomizeFieldItems();
        }

        // 10. Pickup items
        if (Settings.PickupItemsMode > 0)
        {
            progressCallback?.Invoke("Randomizing Pickup Items...", 97);
            RandomizePickup();
        }

        progressCallback?.Invoke("Universal Randomization finished successfully!", 100);
    }

    private string ShufflePwtPool()
    {
        try
        {
            var g = Config.GetGARCData("amxscript");
            if (g?.Files == null || g.Files.Length <= 217) return "WARNING: PWT shuffle skipped. This ROM has no script 217.";
            var fp = new pk3DS.Core.Modding.FacilityPools(g.Files[217], 217);
            if (pk3DS.Core.Modding.FacilityPoolShuffle.ShufflePwt(fp, Util.Rand) == 0) return null;
            g.Files[217] = fp.ToBytes();
            g.Save();
            return null;
        }
        catch (Exception ex)
        {
            return "WARNING: PWT shuffle skipped. " + ex.Message;
        }
    }

    private int[] RandomizeStarters(SpeciesRandomizer speciesRand)
    {
        const int stride = 0x14;
        try
        {
            var g = Config.GetGARCData("encounterstatic");
            if (g?.Files == null || g.Files.Length == 0) return null;

            byte[] data = g.Files[0];
            if (data == null || data.Length < 3 * stride) return null;

            int[] custom = [Settings.CustomStarter1, Settings.CustomStarter2, Settings.CustomStarter3];
            int[] currents = [BitConverter.ToUInt16(data, 0), BitConverter.ToUInt16(data, stride), BitConverter.ToUInt16(data, 2 * stride)];

            if (Settings.StartersMode == 0)
                return currents;

            // Custom starters are exactly what the user typed; a type restriction on top of that
            // would be overriding the one mode that exists to not be random.
            int[] chosen = Settings.StartersMode == 1
                ? custom
                : PickStarterTrio(speciesRand, currents);

            var formRand = new FormRandomizer(Config) { AllowMega = false, AllowAlolanForm = true };
            int[] itemPool = Settings.RandomizeStarterHeldItems
                ? MartRandomizer.BuildItemPool(Config, Config.Info.MaxItemID, Settings.StartersBanBadItems)
                : null;

            for (int i = 0; i < 3; i++)
            {
                int species = chosen[i];
                if (species <= 0 || species > Config.MaxSpeciesID) continue;

                int offset = i * stride;
                BitConverter.GetBytes((ushort)species).CopyTo(data, offset);
                data[offset + 2] = 0;   // base forme unless alternate formes are allowed below
                if (Settings.StartersMode == 2 && Settings.StartersAllowAltFormes)
                    data[offset + 2] = (byte)formRand.GetRandomForme(species);

                if (Settings.RandomizeStarterHeldItems && itemPool is { Length: > 0 })
                    BitConverter.GetBytes((ushort)itemPool[Util.Rand.Next(itemPool.Length)]).CopyTo(data, offset + 8);
            }

            g.Files[0] = data;
            g.Save();

            UpdateStarterStoryText(chosen);
            return chosen;
        }
        catch (Exception ex)
        {
            LastStarterError = ex.Message;
            return null;
        }
    }

    private string LastStarterError;

    private static readonly int[] ExpCurveGameValue = [0, 1, 4, 3, 5, 2]; // combo order -> game growth id

    private void ApplyExpCurves(PersonalInfo[] table)
    {
        int target = ExpCurveGameValue[Math.Max(0, Math.Min(5, Settings.StandardizeExpCurveTarget))];
        const int slow = 5;
        var legends = Legal.GetLegendaryAndMythicalSet(Config.MaxSpeciesID);
        for (int i = 1; i < table.Length; i++)
        {
            if (table[i] == null) continue;
            bool legend = i <= Config.MaxSpeciesID && legends.Contains(i);
            bool strong = legend && table[i].BST >= 600;
            bool useSlow = Settings.ExpCurvePokemonScope switch { 0 => legend, 1 => strong, _ => false };
            table[i].EXPGrowth = useSlow ? slow : target;
        }
    }

    private void RandomizeMoveData(Action<string, int> progressCallback)
    {
        try
        {
            var moves = Config.Moves;
            var gm = Config.GARCMoves;
            if (moves == null || gm == null) { progressCallback?.Invoke("WARNING: move data could not be read; move stats were not randomized.", 54); return; }

            if (Settings.UpdateMovesToGen)
            {
                // Index 1 = current Scarlet/Violet, index 2 = Scarlet/Violet plus the Pokemon Champions changes.
                bool champions = Settings.UpdateMovesGenIndex == 2;
                var res = MoveUpdater.Apply(moves, Config.GetText(TextName.MoveNames), champions, Config.GetText(TextName.Types));
                string logNote = "";
                var renameLog = new List<string>();
                try
                {
                    // The game's own text (not the English one the logic reads), so the new names land in the language being played.
                    bool prevLogic = Config.LogicInEnglish;
                    Config.LogicInEnglish = false;
                    try
                    {
                        string[] ownNames = (string[])Config.GetText(TextName.MoveNames).Clone();
                        var renames = MoveUpdater.RenameMoves(ownNames, Config.Language == 6);
                        if (renames.Count > 0)
                        {
                            // Too long for the move boxes of the battle menu: High Jump Kick (136) and Diamond Storm (591) keep the
                            // name they have in the move-name list. Every other text still gets the new name written out.
                            foreach (var r in renames)
                                if (r.Id is 136 or 591) ownNames[r.Id] = r.Old;
                            Config.SetText(TextName.MoveNames, ownNames);
                            Config.SaveText(TextName.MoveNames);
                            renameLog.AddRange(renames.Select(r => r.Id is 136 or 591
                                ? $"Nombre #{r.Id}: {r.Old} (se queda así en la lista de ataques; en los demás textos pasa a {r.New})"
                                : $"Nombre #{r.Id}: {r.Old} -> {r.New}"));

                            // The old names also appear written out inside other texts (move and item descriptions, battle messages,
                            // trainer dialogue). One pass over every move name, longest first, so "Golpe" (renamed) is never replaced
                            // inside "Golpe Kárate" or "Látigo" inside "Látigo Cepa": only a match that is exactly a renamed move changes.
                            // Case-sensitive. Outside the move-action texts, names under 5 letters are left alone (they can be ordinary words).
                            var renameMap = new Dictionary<string, string>();
                            foreach (var r in renames) renameMap.TryAdd(r.Old, r.New);
                            var knownNames = new HashSet<string>(ownNames.Where(n => !string.IsNullOrWhiteSpace(n)));
                            foreach (var r in renames) knownNames.Add(r.Old);
                            foreach (var (_, nm) in MoveUpdateData.SpanishNames) knownNames.Add(nm);
                            string alternation = string.Join("|", knownNames.OrderByDescending(n => n.Length).Select(System.Text.RegularExpressions.Regex.Escape));
                            var nameRx = new System.Text.RegularExpressions.Regex($@"(?<![\p{{L}}\p{{N}}])(?:{alternation})(?![\p{{L}}\p{{N}}])");
                            foreach (var tn in new[] { TextName.MoveFlavor, TextName.ItemFlavor, TextName.MoveActionText, TextName.ZMoveActionText,
                                                       TextName.BattleMessages, TextName.BattleEncounterText, TextName.BattleTeamText,
                                                       TextName.TutorialText, TextName.TrainerText })
                            {
                                string[] lines = Config.GetText(tn);
                                if (lines == null || lines.Length == 0) continue;
                                bool everyLength = tn is TextName.MoveActionText or TextName.ZMoveActionText;
                                int hits = 0;
                                for (int i = 0; i < lines.Length; i++)
                                {
                                    if (string.IsNullOrEmpty(lines[i])) continue;
                                    string swapped = nameRx.Replace(lines[i], mt =>
                                        renameMap.TryGetValue(mt.Value, out var nw) && (everyLength || mt.Value.Length >= 5) ? nw : mt.Value);
                                    if (swapped != lines[i]) { lines[i] = swapped; hits++; }
                                }
                                if (hits == 0) continue;
                                Config.SetText(tn, lines);
                                Config.SaveText(tn);
                                renameLog.Add($"Texto {tn}: {hits} línea(s) con nombres de ataque actualizados");
                            }
                        }
                    }
                    finally { Config.LogicInEnglish = prevLogic; }
                }
                catch { }
                try
                {
                    string root = Path.GetDirectoryName((RomFSPath ?? "").TrimEnd('\\', '/'));
                    if (!string.IsNullOrEmpty(root) && (res.Log.Count > 0 || renameLog.Count > 0))
                    {
                        string logPath = Path.Combine(root, "MoveUpdate_log.txt");
                        var logLines = new List<string> { $"Moves updated to {(champions ? "Pokemon Champions" : "Scarlet/Violet")} - {res.Log.Count} changed", "" };
                        logLines.AddRange(res.Log);
                        if (renameLog.Count > 0) { logLines.Add(""); logLines.Add($"Move names renamed: {renameLog.Count}"); logLines.AddRange(renameLog); }
                        File.WriteAllLines(logPath, logLines, new UTF8Encoding(true));
                        logNote = $" Full list: {logPath}";
                    }
                }
                catch { }
                progressCallback?.Invoke(res.Checked == 0
                    ? "WARNING: no move matched the update data; moves were not updated."
                    : $"Moves updated to {(champions ? "Pokemon Champions" : "Scarlet/Violet")}: {res.Updated} of {res.Checked} changed" +
                      (res.NamesTrusted ? (res.NameMismatch > 0 ? $" ({res.NameMismatch} skipped: different move in that slot)." : ".")
                                        : " (the move names could not be matched to the data, so only the original moves up to #728 were updated).") + logNote, 54);
            }

            MoveInfoRandomizer.Execute(moves, Settings, Util.Rand);

            // Keep each attack's generic Z-Move in line with its (possibly new) type. Moves added by the Expansion
            // (#729 on) also get their Z power recalculated, as their own data is often wrong.
            for (int i = 1; i < moves.Length; i++)
            {
                if (moves[i] is not Move7 m7 || m7.Category == 0 || Legal.Z_Moves.Contains(i)) continue;
                if (i >= 729) { m7.FixZMove(); continue; }
                if (m7.ZMove is >= 622 and <= 657)
                    m7.ZMove = 622 + Math.Clamp(m7.Type, 0, 17) * 2 + (m7.Category == 2 ? 1 : 0);
            }

            if (Config.Generation == 7)
            {
                var f = gm.Files;
                f[0] = Mini.PackMini([.. moves.Select(m => m.Write())], "WD");
                gm.Files = f;
            }
            else
            {
                var f = gm.Files;
                for (int i = 0; i < moves.Length && i < f.Length; i++)
                    f[i] = moves[i].Write();
                gm.Files = f;
            }
            gm.Save();
        }
        catch (Exception ex)
        {
            progressCallback?.Invoke("WARNING: move data randomization failed: " + ex.Message, 54);
        }
    }

    private void ShuffleTrainerText()
    {
        try
        {
            foreach (var (on, name) in new[] { (Settings.RandomizeTrainerNames, TextName.TrainerNames), (Settings.RandomizeTrainerClassNames, TextName.TrainerClasses) })
            {
                if (!on) continue;
                string[] lines = Config.GetText(name);
                if (lines == null || lines.Length == 0) continue;
                var idx = Enumerable.Range(0, lines.Length).Where(i => !string.IsNullOrWhiteSpace(lines[i])).ToList();
                var pool = idx.Select(i => lines[i]).ToList();
                Util.Shuffle(pool);
                for (int k = 0; k < idx.Count; k++) lines[idx[k]] = pool[k];
                Config.SetText(name, lines);
                Config.SaveText(name);
            }
        }
        catch { }
    }

    private int[] ReadGiftSpecies()
    {
        const int stride = 0x14;
        var g = Config.GetGARCData("encounterstatic");
        byte[] d = g?.Files != null && g.Files.Length > 0 ? g.Files[0] : null;
        if (d == null) return [];
        var result = new int[d.Length / stride];
        for (int i = 0; i < result.Length; i++)
            result[i] = BitConverter.ToUInt16(d, i * stride);
        return result;
    }

    private void UpdateStarterStoryText(int[] chosen)
    {
        if (chosen == null || chosen.Length < 3 || Config == null) return;
        try
        {
            string[] speciesNames = Config.GetText(TextName.SpeciesNames);
            string[] typeNames = Config.GetText(TextName.Types);

            if (Config.Generation == 7)
            {
                var storyGarc = Config.GetGARCData("storytext");
                if (storyGarc?.Files == null || storyGarc.Files.Length == 0) return;

                int textFileIndex = Config.USUM ? 39 : 41;   // the starter-selection text (UPR-ZX's StarterTextOffset)
                if (textFileIndex >= storyGarc.Files.Length) return;

                string[] lines = TextFile.GetStrings(Config, storyGarc.Files[textFileIndex]);
                if (lines == null || lines.Length == 0) return;

                if (Config.USUM)
                {
                    // Descriptors (lines 1, 2, 3): swap the vanilla starter's name where it still appears and
                    // leave the rest of the sentence alone (it holds line breaks and punctuation).
                    int[] vanilla = [722, 725, 728];
                    for (int i = 0; i < 3 && i + 1 < lines.Length; i++)
                    {
                        int spec = chosen[i];
                        if (spec <= 0 || spec >= speciesNames.Length) continue;
                        lines[i + 1] = lines[i + 1].Replace(speciesNames[vanilla[i]], speciesNames[spec]);
                    }

                    // Menu options (lines 14, 15, 16). The confirmation lines (7, 8, 9) use [VAR PKNAME]
                    // and follow the choice by themselves, so they are not rewritten.
                    for (int i = 0; i < 3 && i + 14 < lines.Length; i++)
                    {
                        int spec = chosen[i];
                        if (spec <= 0 || spec >= speciesNames.Length) continue;
                        lines[i + 14] = speciesNames[spec];
                    }

                    // Uhuru's extra starters (lines 18..75), including the Alola trio in their regional slots.
                    pk3DS.Core.Modding.UhuruStarterText.Update(lines, ReadGiftSpecies(), speciesNames);
                }
                else if (Config.SM)
                {
                    // Descriptors (lines 11, 12, 13)
                    if (lines.Length > 13)
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            int spec = chosen[i];
                            if (spec <= 0 || spec >= speciesNames.Length) continue;
                            string sName = speciesNames[spec];
                            int lineIdx = i + 11;
                            int sep = lines[lineIdx].IndexOfAny([':', ',']);
                            if (sep >= 0)
                                lines[lineIdx] = sName + lines[lineIdx].Substring(sep);
                            else
                                lines[lineIdx] = sName;
                        }
                    }

                    // Menu options (lines 1, 2, 3), Confirmations (lines 4, 5, 6), Flavor (lines 35, 36, 37)
                    for (int i = 0; i < 3; i++)
                    {
                        int spec = chosen[i];
                        if (spec <= 0 || spec >= speciesNames.Length) continue;
                        string sName = speciesNames[spec];
                        int typeId = Config.Personal?.Table != null && spec < Config.Personal.Table.Length
                            ? Config.Personal.Table[spec].Types[0]
                            : 0;
                        string tName = typeId < typeNames.Length ? typeNames[typeId] : "Normal";

                        int optionIdx = i + 1;
                        if (optionIdx < lines.Length)
                        {
                            lines[optionIdx] = $"The {tName}-type {sName}";
                        }

                        int confirmIdx = i + 4;
                        if (confirmIdx < lines.Length)
                        {
                            string orig = lines[confirmIdx];
                            string varTag = orig.Contains("[VAR") ? orig.Substring(orig.IndexOf("[VAR")) : "";
                            lines[confirmIdx] = $"Will you choose the {tName}-type Pokémon\\n{sName}?{varTag}";
                        }

                        int flavorIdx = i + 35;
                        if (flavorIdx < lines.Length && lines[flavorIdx].Contains("\\n"))
                        {
                            string flavorSub = lines[flavorIdx].Substring(lines[flavorIdx].IndexOf("\\n"));
                            lines[flavorIdx] = $"The {tName}-type {sName}{flavorSub}";
                        }
                    }
                }

                storyGarc.Files[textFileIndex] = TextFile.GetBytes(Config, lines);
                storyGarc.Save();
            }
            else if (Config.Generation == 6)
            {
                var gameTextGarc = Config.GARCGameText ?? Config.GetGARCData("gametext");
                if (gameTextGarc?.Files != null && gameTextGarc.Files.Length > 0)
                {
                    int textFileIndex = Config.XY ? 63 : 77;
                    if (textFileIndex < gameTextGarc.Files.Length)
                    {
                        string[] lines = TextFile.GetStrings(Config, gameTextGarc.Files[textFileIndex]);
                        if (lines != null && lines.Length > 3)
                        {
                            for (int i = 0; i < 3; i++)
                            {
                                int spec = chosen[i];
                                if (spec <= 0 || spec >= speciesNames.Length) continue;
                                lines[i + 1] = speciesNames[spec];
                            }
                            gameTextGarc.Files[textFileIndex] = TextFile.GetBytes(Config, lines);
                            gameTextGarc.Save();
                        }
                    }
                }
            }
        }
        catch
        {
            // Non-critical, continue
        }
    }

    private static bool IsImportantTrainer(int index) => TrainerTiers.IsImportant(index);

    // Mega/Z, permamega and Dyna/Tera only for trainers whose strongest Pokemon has reached TrainerMegaZMinLevel
    // (0 = no minimum), so the first trainers of the game do not show up with them.
    private bool GimmickLevelReached(TrainerData7 trainer)
    {
        int min = Settings.TrainerMegaZMinLevel;
        if (min <= 0) return true;
        int top = 0;
        foreach (var p in trainer.Pokemon)
            if (p.Level > top) top = p.Level;
        return top >= min;
    }

    // Uhuru lets a trainer Dynamax when the Dynamax Band is in its bag: the 17 trainers that do it in the stock game
    // (all Pokemon World Tournament ones) have it in bag slot 4 in every difficulty. No stock trainer carries a Tera Orb,
    // so giving one (slot 3) is an experiment: it may do nothing. Every trainer, bosses included, gets each with the
    // TrainerMegaZRegularPercent chance.
    private void ApplyTrainerDynaTera(TrainerData7 trainer, TrainerTiers.Tier tier, int id, bool reusePlan,
        Dictionary<int, (bool Dyna, bool Tera)> plan)
    {
        string[] en = Config.EnglishItemNames;
        if (en == null || en.Length == 0) return;
        if (!GimmickLevelReached(trainer)) return;
        ushort ItemId(string name)
        {
            int ix = Array.FindIndex(en, z => Competitive.GameNameComparer.Instance.Equals(z, name));
            return ix > 0 ? (ushort)ix : (ushort)0;
        }
        ushort band = ItemId("Dynamax Band"), orb = ItemId("Tera Orb");
        // Same chance for every trainer, bosses included (unlike Mega/Z, where bosses always get theirs).
        int pct = Math.Clamp(Settings.TrainerMegaZRegularPercent, 0, 100);
        bool dyna, tera;
        if (reusePlan && plan.TryGetValue(id, out var saved)) { dyna = saved.Dyna; tera = saved.Tera; }
        else
        {
            dyna = band > 0 && Util.Rand.Next(100) < pct;
            tera = orb > 0 && Util.Rand.Next(100) < pct;
            if (!reusePlan) plan[id] = (dyna, tera);
        }
        if (dyna) trainer.Item4 = band;
        if (tera) trainer.Item3 = orb;
    }

    // Alternate formes for trainer Pokemon, like the UPR: every non-cosmetic forme of a species is a candidate
    // (Alolan forms, Rotom appliances, Therian formes...), and with TrainerPermaMega a Mega forme without a stone
    // too. Cosmetic formes (same stats, types and abilities as the base) and battle-only formes (Aegislash blade,
    // Castform weather...) are never picked. A team gets at most one permamega and none if it already has a Mega Stone.
    private void ApplyTrainerAltFormes(TrainerData7 trainer, (int Species, int Form)[] forced, bool skipLast)
    {
        var table = Config.Personal?.Table;
        if (table == null) return;
        int maxSpecies = table.Length > 1025 ? 1025 : 807;
        string[] itemNames = Config.GetText(TextName.ItemNames);
        int pct = Math.Clamp(Settings.TrainerMegaZRegularPercent, 0, 100);
        bool permaOn = Settings.TrainerPermaMega && !Settings.NoMegaEvolution && GimmickLevelReached(trainer);

        bool HoldsStone(int item) => item > 0 && item < itemNames.Length && Competitive.CompetitiveValidator.IsMegaStone(itemNames[item]);
        bool teamHasMega = trainer.Pokemon.Any(p => HoldsStone(p.Item));
        bool teamHasPerma = false;

        for (int i = 0; i < trainer.Pokemon.Count; i++)
        {
            if (forced != null && i < forced.Length) continue;                  // later block: keeps block 0's team
            if (skipLast && i == trainer.Pokemon.Count - 1) continue;           // the rival's starter
            var pk = trainer.Pokemon[i];
            if (pk.Form != 0 || pk.Species <= 0 || pk.Species >= table.Length) continue;
            var entry = table[pk.Species];
            if (entry == null || entry.FormeCount <= 1) continue;

            var megaForms = new HashSet<int>(Competitive.CompetitiveDatabase.GetMegaFormIndices(pk.Species, table, maxSpecies));
            var normal = new List<int>();
            var megas = new List<int>();
            for (int f = 1; f < entry.FormeCount; f++)
            {
                int idx = entry.FormeIndex(pk.Species, f, maxSpecies);
                if (idx <= 0 || idx >= table.Length || idx == pk.Species) continue;
                if (megaForms.Contains(idx)) { megas.Add(f); continue; }
                if (Legal.BattleExclusiveForms.Contains(pk.Species)) continue;
                var fe = table[idx];
                if (fe == null) continue;
                bool cosmetic = entry.Stats.SequenceEqual(fe.Stats) && entry.Types.SequenceEqual(fe.Types)
                                && entry.Abilities.SequenceEqual(fe.Abilities);
                if (!cosmetic) normal.Add(f);
            }

            if (permaOn && !teamHasMega && !teamHasPerma && megas.Count > 0 && Util.Rand.Next(100) < pct)
            {
                pk.Form = megas[Util.Rand.Next(megas.Count)];
                if (HoldsStone(pk.Item)) pk.Item = 0;
                teamHasPerma = true;
                continue;
            }
            if (Settings.TrainerAllowAltFormes && normal.Count > 0 && Util.Rand.Next(normal.Count + 1) > 0)
                pk.Form = normal[Util.Rand.Next(normal.Count)];
        }
    }

    // Gives a trainer a Mega Stone and/or a Z-Crystal outside the Competitive mode. Bosses and important trainers
    // always get them, regular ones with TrainerMegaZRegularPercent chance. A Mega needs a Pokemon that can
    // Mega Evolve (the Expansion/Uhuru Megas are in the same list); if the team has none, one slot is swapped for
    // one that can. The Z-Crystal matches the type of the holder's strongest damaging move.
    private void ApplyTrainerMegaZ(TrainerData7 trainer, TrainerTiers.Tier tier, int id, bool reusePlan,
        Dictionary<int, (int Mega, int Z)> plan, MoveRandomizer moveRand, Competitive.CompetitiveBuildEngine engine,
        SpeciesRandomizer speciesRand, ref bool assignedMega, ref bool assignedZ)
    {
        string[] en = Config.EnglishItemNames;
        if (en == null || en.Length == 0) return;
        if (!GimmickLevelReached(trainer)) return;
        ushort ItemId(string name)
        {
            int ix = Array.FindIndex(en, z => Competitive.GameNameComparer.Instance.Equals(z, name));
            return ix > 0 ? (ushort)ix : (ushort)0;
        }
        bool HasStone(int species) =>
            Competitive.CompetitiveDatabase.MegaStoneMap.TryGetValue(species, out var st) && st.Any(n => ItemId(n) > 0);
        var team = trainer.Pokemon;
        // Bosses and important trainers always get a Mega and a Z-Crystal; regular trainers roll the percentage.
        int pct = tier == TrainerTiers.Tier.Regular ? Math.Clamp(Settings.TrainerMegaZRegularPercent, 0, 100) : 100;
        int megaIdx = -1, zIdx = -1;

        if (reusePlan && plan.TryGetValue(id, out var saved))
        {
            // Later difficulty blocks reuse block 0's decision when they share its species.
            if (saved.Mega >= 0 && saved.Mega < team.Count && HasStone(team[saved.Mega].Species)) megaIdx = saved.Mega;
            if (saved.Z >= 0 && saved.Z < team.Count && saved.Z != megaIdx) zIdx = saved.Z;
        }
        else
        {
            if (!assignedMega && Util.Rand.Next(100) < pct)
            {
                var able = Enumerable.Range(0, team.Count).Where(k => HasStone(team[k].Species)).ToList();
                if (able.Count > 0) megaIdx = able[Util.Rand.Next(able.Count)];
                else
                {
                    var allowed = new HashSet<int>(speciesRand.AllowedSpecies.Select(x => (int)x));
                    int slot = team.Count - 1; // last slot: the first one is often a pinned starter or lead
                    if (slot > 0 && Settings.RivalCarriesStarter && TryGetRivalStarter(id, out _)) slot--; // the rival's starter stays
                    var pk = team[slot];
                    int oldBst = Config.Personal[pk.Species]?.BST ?? 400;
                    var legendary = Legal.GetLegendaryAndMythicalSet();
                    // The Mega-capable species closest in strength to the one it replaces (random among the 6 closest),
                    // so an early boss gets Beedrill rather than Charizard.
                    var pool = Competitive.CompetitiveDatabase.MegaStoneMap.Keys
                        .Where(sp => allowed.Contains(sp) && HasStone(sp) && (!legendary.Contains(sp) || legendary.Contains(pk.Species)))
                        .OrderBy(sp => Math.Abs((Config.Personal[sp]?.BST ?? 0) - oldBst))
                        .Take(6).ToList();
                    if (pool.Count > 0)
                    {
                        pk.Species = pool[Util.Rand.Next(pool.Count)];
                        pk.Form = 0;
                        pk.Moves = (Settings.BetterTrainerMovesets ? LevelAppropriateMoves(pk.Species, pk.Form, pk.Level) : null)
                                   ?? moveRand.GetRandomMoveset(pk.Species);
                        trainer.Flag = true; // custom moves, so the new species does not keep the old one's
                        megaIdx = slot;
                    }
                }
            }
            if (!assignedZ && Util.Rand.Next(100) < pct)
            {
                var order = Enumerable.Range(0, team.Count).Where(k => k != megaIdx).OrderBy(_ => Util.Rand.Next()).ToList();
                if (order.Count > 0) zIdx = order[0];
            }
            if (!reusePlan) plan[id] = (megaIdx, zIdx);
        }

        if (megaIdx >= 0)
        {
            var pk = team[megaIdx];
            var pi = Config.Personal[pk.Species];
            ushort stone = engine.TryAssignMegaStone(pk.Species, en, ref assignedMega, pi);
            if (stone > 0) pk.Item = stone;
        }

        if (zIdx >= 0 && !assignedZ)
        {
            var pk = team[zIdx];
            int[] mv = pk.Moves;
            bool Damaging(int m) => m > 0 && m < Config.Moves.Length && Config.Moves[m].Category != 0 && Config.Moves[m].Power > 0;
            if (mv == null || !mv.Any(Damaging))
            {
                pk.Moves = moveRand.GetRandomMoveset(pk.Species);
                trainer.Flag = true;
                mv = pk.Moves;
            }
            int best = mv.Where(Damaging).OrderByDescending(m => Config.Moves[m].Power).FirstOrDefault();
            if (best > 0 && Competitive.CompetitiveDatabase.TypeZCrystals.TryGetValue(Config.Moves[best].Type, out var crystal))
            {
                ushort z = ItemId(crystal);
                if (z > 0) { pk.Item = z; assignedZ = true; }
            }
        }
    }

    private void ApplyBattleStyle(TrainerData7 trainer)
    {
        if (trainer == null) return;

        BattleMode? want = Settings.BattleStyleMode switch
        {
            1 => Util.Rand.Next(2) == 0 ? BattleMode.Singles : BattleMode.Doubles,
            2 => Settings.BattleStyleChoice == 1 ? BattleMode.Doubles : BattleMode.Singles,
            _ => Settings.DoubleBattleMode ? BattleMode.Doubles : null,
        };
        if (want is not { } mode) return;

        // Leave multi battles alone whatever the setting says: they are scripted pairs, and
        // rewriting one to Singles orphans the partner trainer the script still expects.
        if (trainer.Mode == BattleMode.Multi) return;

        trainer.Mode = mode;

        // A doubles trainer needs the "Doubles" AI bit as well: without it the AI plays as if the battle were singles and its
        // Pokémon pick their own partner as a target.
        if (mode == BattleMode.Doubles) trainer.AI |= (int)TrainerAI.Doubles;

        if (mode == BattleMode.Doubles && trainer.Pokemon.Count == 1)
        {
            trainer.Pokemon.Add(trainer.Pokemon[0].Clone());
            trainer.NumPokemon = trainer.Pokemon.Count;
        }
    }

    private int PickTrainerSpecies(SpeciesRandomizer speciesRand, int original, int theme,
                                   bool isLegendarySlot = false, List<int> allowedLegendaries = null)
    {
        if (isLegendarySlot && allowedLegendaries != null && allowedLegendaries.Count > 0)
        {
            if (theme >= 0)
            {
                var typed = allowedLegendaries.Where(s => Config.Personal[s]?.Types?.Contains(theme) == true).ToList();
                if (typed.Count > 0) return typed[Util.Rand.Next(typed.Count)];
            }
            return allowedLegendaries[Util.Rand.Next(allowedLegendaries.Count)];
        }

        // A themed trainer's slots must land on the theme, so that wins over how the mode would
        // otherwise pick: an even-distribution draw that ignored the theme would simply undo it.
        if (theme >= 0)
            return speciesRand.GetRandomSpeciesType(original, theme);

        return Settings.TrainerPokemonMode switch
        {
            TrainerThemes.RandomEvenDistribution => speciesRand.GetEvenDistributionSpecies(),
            // With "Try to use Pokemon with similar strength" on, keep the fixed per-species map (a family follows
            // its replacement family). With it off nothing is being matched, so every slot is its own random draw.
            _ => Settings.TrainerTrySimilarStrength ? speciesRand.GetMappedSpecies(original) : speciesRand.GetRandomSpecies(original),
        };
    }

    private int RefineTrainerPick(SpeciesRandomizer speciesRand, int original, int chosen,
                                  HashSet<int> placed, HashSet<int> teamTypes, bool diverse, int theme = -1,
                                  bool isLegendarySlot = false, List<int> allowedLegendaries = null)
    {
        bool avoid = Settings.TrainerAvoidDuplicates;
        if (theme >= 0) diverse = false;
        if (!avoid && !diverse) return chosen;

        int Reroll()
        {
            if (isLegendarySlot && allowedLegendaries != null && allowedLegendaries.Count > 0)
            {
                if (theme >= 0)
                {
                    var typed = allowedLegendaries.Where(s => Config.Personal[s]?.Types?.Contains(theme) == true).ToList();
                    if (typed.Count > 0) return typed[Util.Rand.Next(typed.Count)];
                }
                return allowedLegendaries[Util.Rand.Next(allowedLegendaries.Count)];
            }
            if (theme >= 0)
                return speciesRand.GetRandomSpeciesType(original, theme);
            if (Settings.TrainerPokemonMode == TrainerThemes.RandomEvenDistribution)
                return speciesRand.GetEvenDistributionSpecies();
            return speciesRand.GetRandomSpecies(original);
        }

        bool InRange(int s) => s > 0 && s <= Config.MaxSpeciesID;
        bool NotDuplicate(int s) => !avoid || !placed.Contains(s);
        bool AddsType(int s) => !diverse || TypeRestrictions.TypesOf(Config, s).Any(t => !teamTypes.Contains(t));

        if (InRange(chosen) && NotDuplicate(chosen) && AddsType(chosen)) return chosen;

        // Both constraints first.
        for (int attempt = 0; attempt < 60; attempt++)
        {
            int c = Reroll();
            if (InRange(c) && NotDuplicate(c) && AddsType(c)) return c;
        }

        // Then just the duplicate rule, which is the one a player actually notices.
        if (avoid)
        {
            for (int attempt = 0; attempt < 40; attempt++)
            {
                int c = Reroll();
                if (InRange(c) && !placed.Contains(c)) return c;
            }
        }

        return chosen;
    }

    private int[] PickStarterTrio(SpeciesRandomizer speciesRand, int[] currents)
    {
        int Pick(int current) => Settings.StartersMode == 3
            ? PickStarterWithEvolutions(speciesRand, current)
            : speciesRand.GetRandomSpecies(current);

        bool Acceptable(int species) =>
            species > 0 && species <= Config.MaxSpeciesID &&
            (!Settings.StarterNoDualTypes || TypeRestrictions.IsMonoType(Config, species));

        // A species of a required type, or 0 when the pool has none after a bounded search.
        int PickOfType(int current, int type)
        {
            for (int attempt = 0; attempt < 300; attempt++)
            {
                int c = Pick(current);
                if (Acceptable(c) && TypeRestrictions.HasType(Config, c, type)) return c;
            }
            return 0;
        }

        int PickAny(int current)
        {
            for (int attempt = 0; attempt < 300; attempt++)
            {
                int c = Pick(current);
                if (Acceptable(c)) return c;
            }
            return speciesRand.GetRandomSpecies(current);
        }

        switch (Settings.StarterTypeRestriction)
        {
            case 1: // Fire, Water, Grass
            case 2: // any type triangle
            {
                var triangles = Settings.StarterTypeRestriction == 1
                    ? [[Competitive.PokemonTypes.Fire, Competitive.PokemonTypes.Water, Competitive.PokemonTypes.Grass]]
                    : TypeRestrictions.FindTypeTriangles();

                // Shuffled so a failed triangle is not retried in the same order every run.
                var order = triangles.OrderBy(_ => Util.Rand.Next()).ToList();
                foreach (var triangle in order)
                {
                    int[] picks = new int[3];
                    bool ok = true;
                    for (int i = 0; i < 3 && ok; i++)
                    {
                        picks[i] = PickOfType(currents[i], triangle[i]);
                        if (picks[i] == 0) ok = false;
                    }
                    if (ok) return picks;
                }
                break;
            }

            case 3: // unique - no two starters share a type
            {
                for (int attempt = 0; attempt < 400; attempt++)
                {
                    int[] picks = [PickAny(currents[0]), PickAny(currents[1]), PickAny(currents[2])];
                    if (!TypeRestrictions.SharesType(Config, picks[0], picks[1]) &&
                        !TypeRestrictions.SharesType(Config, picks[0], picks[2]) &&
                        !TypeRestrictions.SharesType(Config, picks[1], picks[2]))
                        return picks;
                }
                break;
            }

            case 4: // all three of one chosen type
            {
                int type = Settings.StarterSingleType;
                int[] picks = new int[3];
                bool ok = true;
                for (int i = 0; i < 3 && ok; i++)
                {
                    picks[i] = PickOfType(currents[i], type);
                    if (picks[i] == 0) ok = false;
                }
                if (ok) return picks;
                break;
            }
        }

        // No restriction, or none that could be met.
        return [PickAny(currents[0]), PickAny(currents[1]), PickAny(currents[2])];
    }

    private int PickStarterWithEvolutions(SpeciesRandomizer speciesRand, int current)
    {
        for (int attempt = 0; attempt < 200; attempt++)
        {
            int candidate = speciesRand.GetRandomSpecies(current);
            if (candidate > 0 && ChainLength(candidate) >= 3) return candidate;
        }
        return speciesRand.GetRandomSpecies(current);
    }

    private int ChainLength(int species)
    {
        int best = 1;
        try
        {
            if (Config.Evolutions == null || species < 0 || species >= Config.Evolutions.Length) return 1;
            var set = Config.Evolutions[species];
            if (set?.PossibleEvolutions == null) return 1;

            foreach (var evo in set.PossibleEvolutions)
            {
                if (evo == null || evo.Method == 0 || evo.Species <= 0 || evo.Species == species) continue;
                if (evo.Species >= Config.Evolutions.Length) continue;

                // One level deeper only: three stages is the question being asked, and following
                // arbitrary depth risks a cycle on a randomized evolution table.
                int next = 1;
                var nextSet = Config.Evolutions[evo.Species];
                if (nextSet?.PossibleEvolutions != null &&
                    nextSet.PossibleEvolutions.Any(e => e != null && e.Method != 0 && e.Species > 0 && e.Species != evo.Species))
                    next = 2;

                best = Math.Max(best, 1 + next);
            }
        }
        catch { return 1; }
        return best;
    }

    // Story-text lines of each trade's own dialogue that name the Pokémon (USUM's Route 2 trade is hardcoded, SM's is not).
    private static int[] HardcodedTradeLines(int trade, bool usum) => trade switch
    {
        0 when usum => [20, 21, 22],
        1 => [26, 28, 30],
        2 => [32, 33, 34, 36],
        3 => [38, 39, 40, 42],
        4 => [44, 45, 46, 48],
        5 => [50, 51, 52, 54],
        6 => [56, 57, 58, 60],
        _ => [],
    };

    private void RandomizeTrades(SpeciesRandomizer speciesRand)
    {
        const int stride = 0x34;
        try
        {
            if (Config.Generation != 7) return;   // the 0x34-byte trade record is the Gen 7 layout

            var g = Config.GetGARCData("encounterstatic");
            if (g?.Files == null || g.Files.Length <= 4) return;

            byte[] data = g.Files[4];
            if (data == null || data.Length < stride) return;

            string[] speciesNames = Config.GetText(TextName.SpeciesNames);
            string Name(int species) => species > 0 && species < speciesNames.Length ? speciesNames[species] : "";

            // The nickname and the OT name are not in the trade record: it holds indexes into a story-text file
            // (file 14 in USUM, 12 in SM), which also has the NPC's own lines about the trade.
            var storyGarc = Config.GetGARCData("storytext");
            int textIndex = Config.USUM ? 14 : 12;
            string[] tradeText = null;
            if (storyGarc?.Files != null && textIndex < storyGarc.Files.Length)
                tradeText = TextFile.GetStrings(Config, storyGarc.Files[textIndex]);
            bool textChanged = false;

            // Same limits as UPR-ZX: 10 letters for a nickname, 7 for an OT name.
            string[] nickPool = Settings.TradesRandomizeNicknames
                ? [.. speciesNames.Skip(1).Where(n => !string.IsNullOrWhiteSpace(n) && n.Length <= 10 && n is not ("???" or "-----")).Distinct()]
                : [];
            string[] otPool = [];
            if (Settings.TradesRandomizeOTs)
            {
                string[] trainerNames = Config.GetText(TextName.TrainerNames);
                if (trainerNames != null)
                    otPool = [.. trainerNames.Where(n => n != null && n.Length is >= 3 and <= 7 && n.All(char.IsLetter)).Distinct()];
            }
            int[] itemPool = Settings.TradesRandomizeItems
                ? MartRandomizer.BuildItemPool(Config, Config.Info.MaxItemID, true)
                : null;

            var usedNicks = new HashSet<string>();
            var usedOTs = new HashSet<string>();
            string Pick(string[] pool, HashSet<string> used)
            {
                if (pool.Length == 0 || used.Count >= pool.Length) return null;
                string pick;
                do pick = pool[(int)(Util.Random32() % (uint)pool.Length)];
                while (used.Contains(pick));
                used.Add(pick);
                return pick;
            }

            int count = data.Length / stride;
            for (int i = 0; i < count; i++)
            {
                int offset = i * stride;
                if (offset + stride > data.Length) break;

                int oldGiven = BitConverter.ToUInt16(data, offset);
                int oldRequest = BitConverter.ToUInt16(data, offset + 0x2C);
                int newGiven = oldGiven;
                int newRequest = oldRequest;

                if (oldGiven > 0 && oldGiven <= Config.MaxSpeciesID)
                {
                    int r = speciesRand.GetRandomSpecies(oldGiven);
                    if (r > 0 && r <= Config.MaxSpeciesID)
                    {
                        newGiven = r;
                        BitConverter.GetBytes((ushort)newGiven).CopyTo(data, offset);
                        data[offset + 4] = 0;   // base forme
                    }
                }

                // Mode 1 changes only what you receive; mode 2 also changes what is asked for.
                // A trade that asks for the same species it gives keeps doing so.
                if (oldRequest == oldGiven)
                    newRequest = newGiven;
                else if (Settings.TradesMode >= 2 && oldRequest > 0 && oldRequest <= Config.MaxSpeciesID)
                {
                    int r = speciesRand.GetRandomSpecies(oldRequest);
                    if (r > 0 && r <= Config.MaxSpeciesID) newRequest = r;
                }
                if (newRequest != oldRequest)
                    BitConverter.GetBytes((ushort)newRequest).CopyTo(data, offset + 0x2C);

                if (tradeText != null)
                {
                    int nickIdx = BitConverter.ToUInt16(data, offset + 2);
                    if (nickIdx < tradeText.Length)
                    {
                        string nick = Pick(nickPool, usedNicks);
                        if (nick != null)
                        {
                            tradeText[nickIdx] = nick;
                            textChanged = true;
                        }
                        else if (newGiven != oldGiven && string.Equals(tradeText[nickIdx], Name(oldGiven), StringComparison.OrdinalIgnoreCase))
                        {
                            // The nickname was just the species name: it follows the new species.
                            tradeText[nickIdx] = Name(newGiven);
                            textChanged = true;
                        }
                    }

                    int otIdx = BitConverter.ToUInt16(data, offset + 0x18);
                    if (otIdx < tradeText.Length)
                    {
                        string ot = Pick(otPool, usedOTs);
                        if (ot != null)
                        {
                            tradeText[otIdx] = ot;
                            textChanged = true;
                        }
                    }

                    // The NPC's own dialogue names the Pokémon too.
                    foreach (int line in HardcodedTradeLines(i, Config.USUM))
                    {
                        if (line >= tradeText.Length) continue;
                        string text = tradeText[line];
                        string updated = text;
                        if (newRequest != oldRequest && Name(oldRequest).Length > 0)
                            updated = updated.Replace(Name(oldRequest), Name(newRequest));
                        if (newGiven != oldGiven && Name(oldGiven).Length > 0)
                            updated = updated.Replace(Name(oldGiven), Name(newGiven));
                        if (updated == text) continue;
                        tradeText[line] = updated;
                        textChanged = true;
                    }
                }

                if (Settings.TradesRandomizeOTs)
                    BitConverter.GetBytes(Util.Random32()).CopyTo(data, offset + 0x10);   // trainer ID + secret ID

                if (Settings.TradesRandomizeIVs)
                {
                    for (int iv = 0; iv < 6; iv++)
                        data[offset + 6 + iv] = (byte)(Util.Random32() % 32);
                }

                if (itemPool is { Length: > 0 })
                {
                    int item = itemPool[(int)(Util.Random32() % (uint)itemPool.Length)];
                    BitConverter.GetBytes((short)item).CopyTo(data, offset + 0x14);
                }
            }

            g.Files[4] = data;
            g.Save();

            if (textChanged && tradeText != null)
            {
                storyGarc.Files[textIndex] = TextFile.GetBytes(Config, tradeText);
                storyGarc.Save();
            }
        }
        catch
        {
            // As above: a malformed or missing trade file must not take the run down.
        }
    }

    private void RandomizePickup()
    {
        const int columns = 10;
        const int stride = columns + 2;

        try
        {
            var g = Config.GetlzGARCData("pickup");
            if (g == null || g.FileCount == 0) return;

            byte[] data = g[0];
            if (data == null || data.Length < 4) return;

            int rows = BitConverter.ToUInt16(data, 0) - 1;
            if (rows <= 0) return;

            var itemNames = Config.GetText(TextName.ItemNames);
            int maxItem = Config.Info.MaxItemID > 0 ? Config.Info.MaxItemID : 800;
            if (itemNames != null && itemNames.Length > 0)
                maxItem = Math.Min(maxItem, itemNames.Length - 1);
            if (maxItem < 1) return;

            // Pickup can hand this out from the first route, so no Z-Crystals here.
            var zFilter = new ZCrystalFilter(itemNames);

            bool Usable(int id)
            {
                if (Settings.PickupBanBadItems && Array.IndexOf(PickupBannedItems, id) >= 0) return false;
                if (zFilter.IsZCrystal(id)) return false;
                if (itemNames == null || id >= itemNames.Length) return true;
                string nm = itemNames[id]?.Trim();
                return !string.IsNullOrEmpty(nm) && nm is not ("???" or "-----");
            }

            for (int i = 0; i < rows; i++)
            {
                int offset = 4 + (i * stride);
                if (offset + 2 > data.Length) break;

                int item = 0;
                // Bounded rather than do/while: if a ROM has almost nothing nameable left, an
                // unbounded loop here would hang the whole randomization.
                for (int tries = 0; tries < 256; tries++)
                {
                    int candidate = (int)(Util.Random32() % (uint)maxItem) + 1;
                    if (!Usable(candidate)) continue;
                    item = candidate;
                    break;
                }
                if (item == 0) continue;   // leave the original entry alone

                BitConverter.GetBytes((ushort)item).CopyTo(data, offset);
            }

            g[0] = data;
            g.Save();
        }
        catch
        {
            // A missing or short pickup GARC must not take the whole randomization down with it;
            // every other step has already written by this point.
        }
    }

    private static readonly int[] PickupBannedItems =
        [0x1B, 0x4B, 0x4C, 0x4D, 0x12, 0x121, 0x122, 0x123, 0x124];

    private static int GenerateSeed(string seedStr)
    {
        if (string.IsNullOrWhiteSpace(seedStr))
            return Environment.TickCount;
            
        if (int.TryParse(seedStr, out int numSeed))
            return numSeed;
            
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes(seedStr));
        return BitConverter.ToInt32(hash, 0);
    }

    private void ApplyFullTMCompatibility(PersonalInfo[] table)
    {
        // The located TM count (128 once expanded). _codeBin is null on Uhuru, where the stock table is 100.
        int maxTm = _codeBin == null ? 100 : (pk3DS.Core.Modding.TMTable.Locate(_codeBin, out _)?.Count ?? 100);
        for (int i = 1; i < table.Length; i++)
        {
            var tmhm = table[i].TMHM;
            if (tmhm == null)
                continue;

            for (int j = 0; j < Math.Min(maxTm, tmhm.Length); j++)
                tmhm[j] = true;

            table[i].TMHM = tmhm;
        }
    }

    private void ApplyFullHMCompatibility(PersonalInfo[] table)
    {
        if (Config.Generation != 6) return;
        for (int i = 1; i < table.Length; i++)
        {
            var tmhm = table[i].TMHM;
            if (tmhm == null || tmhm.Length <= 100)
                continue;

            for (int j = 100; j < tmhm.Length; j++)
                tmhm[j] = true;

            table[i].TMHM = tmhm;
        }
    }

    // Held items a trainer's Pokemon may be given: same pools as Universal Pokemon Randomizer ZX (no key items, TMs,
    // mission items, Z-Crystals or Mega Stones). "Sensible" keeps the older short list of battle items.
    private static readonly int[] AllHeldItems = [213, 217, 220, 221, 222, 230, 232, 233, 234, 237, 238, 239, 240, 241, 242, 243, 244, 245, 246, 247, 248, 249, 250, 251, 253, 254, 255, 265, 266, 267, 268, 269, 270, 272, 273, 276, 277, 278, 279, 280, 281, 282, 283, 284, 285, 286, 287, 288, 295, 296, 297, 298, 299, 300, 301, 302, 303, 304, 305, 306, 307, 308, 309, 310, 311, 312, 313, 314, 315, 316, 317, 318, 326, 327, 149, 150, 151, 152, 153, 154, 155, 156, 157, 158, 159, 160, 161, 162, 163, 184, 185, 186, 187, 188, 189, 190, 191, 192, 193, 194, 195, 196, 197, 198, 199, 200, 201, 202, 203, 204, 205, 206, 207, 208, 209, 210, 211, 212, 43, 214, 219, 271, 275, 541, 542, 545, 546, 547, 548, 549, 550, 551, 552, 553, 554, 555, 556, 557, 558, 559, 560, 561, 562, 563, 564, 538, 539, 540, 543, 544, 639, 649, 686, 687, 688, 715, 640, 644, 650, 846, 881, 882, 883, 884, 879, 880];

    private static readonly int[] ConsumableHeldItems = [149, 150, 151, 152, 153, 154, 155, 156, 157, 158, 159, 160, 161, 162, 163, 184, 185, 186, 187, 188, 189, 190, 191, 192, 193, 194, 195, 196, 197, 198, 199, 200, 201, 202, 203, 204, 205, 206, 207, 208, 209, 210, 211, 212, 43, 214, 219, 271, 275, 541, 542, 545, 546, 547, 548, 549, 550, 551, 552, 553, 554, 555, 556, 557, 558, 559, 560, 561, 562, 563, 564, 639, 648, 649, 686, 687, 688, 715, 846, 881, 882, 883, 884];

    private static bool TryGetRivalStarter(int trainerIndex, out int starterIndex)
    {
        // Hau's variants (variant 0: Grass player, variant 1: Fire player, variant 2: Water player)
        // Hau takes the weak starter: (variant + 2) % 3
        int[] hauBases = [491, 12, 74, 77, 215, 218, 438, 447, 450, 494, 350, 356];
        foreach (int b in hauBases)
        {
            if (trainerIndex >= b && trainerIndex <= b + 2)
            {
                int variant = trainerIndex - b;
                starterIndex = (variant + 2) % 3;
                return true;
            }
        }

        // Kukui's variants (variant 0, 1, 2)
        // Kukui takes the strong starter: (variant + 1) % 3
        int[] kukuiBases = [477];
        foreach (int b in kukuiBases)
        {
            if (trainerIndex >= b && trainerIndex <= b + 2)
            {
                int variant = trainerIndex - b;
                starterIndex = (variant + 1) % 3;
                return true;
            }
        }

        starterIndex = -1;
        return false;
    }

    private int GetEvolvedStarterForLevel(int baseStarter, int level)
    {
        if (baseStarter <= 0 || baseStarter > Config.MaxSpeciesID) return baseStarter;
        var evos = Config.Evolutions;
        if (evos == null || baseStarter >= evos.Length) return baseStarter;

        int stage = level >= 34 ? 2 : (level >= 16 ? 1 : 0);
        int current = baseStarter;
        for (int i = 0; i < stage; i++)
        {
            if (current >= evos.Length) break;
            var next = evos[current]?.PossibleEvolutions?.FirstOrDefault(e => e != null && e.Species > 0 && e.Species != current);
            if (next == null) break;
            current = next.Species;
        }
        return current;
    }

    private void RandomizeFieldItems()
    {
        if (Config.Generation != 7) return;
        try
        {
            var ed = Config.GetlzGARCData("encdata");
            if (ed == null || ed.FileCount < 11) return;

            var itemNames = Config.GetText(TextName.ItemNames);
            int maxItem = Config.Info.MaxItemID > 0 ? Config.Info.MaxItemID : 800;
            if (itemNames != null && itemNames.Length > 0)
                maxItem = Math.Min(maxItem, itemNames.Length - 1);
            var zFilter = new ZCrystalFilter(itemNames);
            // Same item pool as the shops (no key / junk / Z items; Uhuru's wanted extras included)
            _fieldPool = MartRandomizer.BuildItemPool(Config, maxItem, false);

            // Collect all existing field items if in shuffle mode
            var collectedItems = new List<ushort>();
            int worldCount = ed.FileCount / 11;

            if (Settings.FieldItemsMode == 1) // Shuffle
            {
                for (int w = 0; w < worldCount; w++)
                {
                    int index = w * 11;
                    if (index >= ed.FileCount) break;
                    byte[] edFile = ed[index];
                    if (edFile == null || edFile.Length < 4) continue;
                    byte[][] envData = Mini.UnpackMini(edFile, "ED");
                    if (envData == null || envData.Length <= 10) continue;
                    byte[][] itemDataFull = Mini.UnpackMini(envData[10], "EI");
                    if (itemDataFull == null) itemDataFull = []; // a zone may have berry piles but no field items

                    foreach (var itemData in itemDataFull)
                    {
                        if (itemData == null || itemData.Length < 4) continue;
                        int count = BitConverter.ToInt32(itemData, 0);
                        for (int i = 0; i < count; i++)
                        {
                            int dataId = 4 + i * 64 + 48;
                            if (dataId + 2 <= itemData.Length)
                            {
                                ushort it = BitConverter.ToUInt16(itemData, dataId);
                                if (it > 0) collectedItems.Add(it);
                            }
                        }
                    }

                    // Berry piles (EB block): 7 item slots per pile, shuffled in the same pool
                    byte[][] pilesFull = envData.Length > 11 ? Mini.UnpackMini(envData[11], "EB") : null;
                    if (pilesFull == null) continue;
                    foreach (var pile in pilesFull)
                        foreach (int off in BerryPileSlots(pile))
                        {
                            ushort it = BitConverter.ToUInt16(pile, off);
                            if (it > 0) collectedItems.Add(it);
                        }
                }
                collectedItems = collectedItems.OrderBy(_ => Util.Rand.Next()).ToList();
            }

            // Shuffle mode: ground items are shuffled inside their own category; berry piles use the mixed pool
            var groundPools = new List<ushort>[] { [], [], [] };
            var groundIdx = new int[3];
            if (Settings.FieldItemsMode == 1)
            {
                for (int w = 0; w < worldCount; w++)
                {
                    int index = w * 11;
                    if (index >= ed.FileCount) break;
                    byte[] edFile = ed[index];
                    if (edFile == null || edFile.Length < 4) continue;
                    byte[][] envData = Mini.UnpackMini(edFile, "ED");
                    if (envData == null || envData.Length <= 10) continue;
                    byte[][] full = Mini.UnpackMini(envData[10], "EI") ?? [];
                    foreach (var itemData in full)
                    {
                        if (itemData == null || itemData.Length < 4) continue;
                        int count = BitConverter.ToInt32(itemData, 0);
                        for (int i = 0; i < count; i++)
                        {
                            int dataId = 4 + i * 64 + 48;
                            if (dataId + 2 > itemData.Length) continue;
                            ushort it = BitConverter.ToUInt16(itemData, dataId);
                            if (it > 0) groundPools[FieldCategory(it)].Add(it);
                        }
                    }
                }
                for (int c = 0; c < 3; c++) groundPools[c] = groundPools[c].OrderBy(_ => Util.Rand.Next()).ToList();
            }

            int shuffleIdx = 0;
            for (int w = 0; w < worldCount; w++)
            {
                int index = w * 11;
                if (index >= ed.FileCount) break;
                byte[] edFile = ed[index];
                if (edFile == null || edFile.Length < 4) continue;
                byte[][] envData = Mini.UnpackMini(edFile, "ED");
                if (envData == null || envData.Length <= 10) continue;
                byte[][] itemDataFull = Mini.UnpackMini(envData[10], "EI");
                if (itemDataFull == null) itemDataFull = []; // a zone may have berry piles but no field items

                bool modified = false;
                foreach (var itemData in itemDataFull)
                {
                    if (itemData == null || itemData.Length < 4) continue;
                    int count = BitConverter.ToInt32(itemData, 0);
                    for (int i = 0; i < count; i++)
                    {
                        int dataId = 4 + i * 64 + 48;
                        if (dataId + 2 <= itemData.Length)
                        {
                            ushort currentItem = BitConverter.ToUInt16(itemData, dataId);
                            if (currentItem == 0) continue;

                            ushort newItem = currentItem;
                            if (Settings.FieldItemsMode == 1) // Shuffle
                            {
                                // same category only: red ball stays an item, yellow ball stays a TM, Z stays Z
                                int cc = FieldCategory(currentItem);
                                var pool = groundPools[cc];
                                if (pool.Count > 0) newItem = pool[groundIdx[cc]++ % pool.Count];
                            }
                            else // Random
                            {
                                newItem = (ushort)GetRandomFieldItemFor(currentItem, maxItem, zFilter, itemNames);
                            }

                            // Uhuru: some ordinary ground / hidden (Stoutland) items become the mod's competitive held items
                            if (UhuruCompetitiveRoll(currentItem)) newItem = (ushort)UhuruCompetitiveIds[Util.Rand.Next(UhuruCompetitiveIds.Length)];

                            BitConverter.GetBytes(newItem).CopyTo(itemData, dataId);
                            modified = true;
                        }
                    }
                }

                // Berry piles: same pool / same picker as every other field item
                bool pilesModified = false;
                byte[][] pilesData = envData.Length > 11 ? Mini.UnpackMini(envData[11], "EB") : null;
                if (pilesData != null)
                {
                    foreach (var pile in pilesData)
                        foreach (int off in BerryPileSlots(pile))
                        {
                            ushort cur = BitConverter.ToUInt16(pile, off);
                            if (cur == 0) continue;
                            ushort ni = cur;
                            if (Settings.FieldItemsMode == 1)
                            {
                                if (shuffleIdx < collectedItems.Count) ni = collectedItems[shuffleIdx++];
                            }
                            else ni = (ushort)GetRandomFieldItem(maxItem, zFilter, itemNames);
                            BitConverter.GetBytes(ni).CopyTo(pile, off);
                            pilesModified = true;
                        }
                }

                if (modified || pilesModified)
                {
                    if (modified) envData[10] = Mini.PackMini(itemDataFull, "EI");
                    if (pilesModified) envData[11] = Mini.PackMini(pilesData, "EB");
                    ed[index] = Mini.PackMini(envData, "ED");
                }
            }

            ed.Save();
        }
        catch
        {
            // A missing or malformed encdata GARC must not halt the overall process
        }
    }

    // Byte offsets of the item slots of one berry-pile record set (EB entry): a count byte, then
    // 68-byte piles with 7 u16 item ids at +54. Piles that do not fit the data are skipped.
    private static IEnumerable<int> BerryPileSlots(byte[] pile)
    {
        if (pile == null || pile.Length < 4) yield break;
        int count = pile[0];
        for (int j = 0; j < count; j++)
        {
            int baseOff = 4 + j * 68;
            if (baseOff + 68 > pile.Length) yield break;
            for (int k = 0; k < 7; k++)
                yield return baseOff + 54 + k * 2;
        }
    }

    // Field ball categories: 0 = ordinary item, 1 = TM/HM, 2 = Z-Crystal. Detected by item id (names are
    // language dependent, so the old name-based Z filter missed Spanish "... Z" crystals).
    private static readonly HashSet<ushort> FieldTMs = [.. Legal.Pouch_TMHM_SM];
    private static readonly HashSet<ushort> FieldZs = [.. Legal.Pouch_ZCrystal_SM, .. Legal.Pouch_ZCrystal_USUM];

    private static int FieldCategory(int item) => FieldTMs.Contains((ushort)item) ? 1 : FieldZs.Contains((ushort)item) ? 2 : 0;

    private int GetRandomFieldItemFor(int currentItem, int maxItem, ZCrystalFilter zFilter, string[] itemNames)
    {
        int cat = FieldCategory(currentItem);
        if (cat == 1)
        {
            var tms = Legal.Pouch_TMHM_SM;
            return tms[Util.Rand.Next(tms.Length)];
        }
        if (cat == 2)
        {
            var zs = Legal.Pouch_ZCrystal_SM;
            return zs[Util.Rand.Next(zs.Length)];
        }
        for (int tries = 0; tries < 500; tries++)
        {
            int item = GetRandomFieldItem(maxItem, zFilter, itemNames);
            if (FieldCategory(item) == 0) return item;
        }
        return currentItem;
    }

    // Uhuru's competitive held items (Pure Incense ... Fairy Feather, ids 885-895). They are always in the shops; this
    // gives them a share of the ground / Stoutland items too (TM and Z balls are left alone).
    private static readonly int[] UhuruCompetitiveIds = [885, 886, 887, 888, 889, 890, 891, 892, 893, 894, 895];
    private const int UhuruCompetitiveChance = 12; // percent of ordinary ground items

    private static bool UhuruCompetitiveRoll(int currentItem) =>
        pk3DS.Core.Modding.UhuruGuard.Active && FieldCategory(currentItem) == 0 && Util.Rand.Next(100) < UhuruCompetitiveChance;

    private int[] _fieldPool;

    private int GetRandomFieldItem(int maxItem, ZCrystalFilter zFilter, string[] itemNames)
    {
        if (_fieldPool != null && _fieldPool.Length > 0)
        {
            for (int tries = 0; tries < 200; tries++)
            {
                int pick = _fieldPool[Util.Rand.Next(_fieldPool.Length)];
                if (zFilter != null && zFilter.IsZCrystal(pick)) continue;
                if (Settings.FieldItemsBanBadItems && Array.IndexOf(PickupBannedItems, pick) >= 0) continue;
                return pick;
            }
        }
        for (int tries = 0; tries < 200; tries++)
        {
            int item = Util.Rand.Next(1, maxItem + 1);
            if (zFilter != null && zFilter.IsZCrystal(item)) continue;
            if (Legal.Pouch_Key_SM.Contains((ushort)item)) continue;
            if (Settings.FieldItemsBanBadItems)
            {
                if (Array.IndexOf(PickupBannedItems, item) >= 0) continue;
            }
            if (itemNames != null && item < itemNames.Length)
            {
                string nm = itemNames[item]?.Trim();
                if (string.IsNullOrEmpty(nm) || nm is "???" or "-----") continue;
            }
            return item;
        }
        return 1; // Master Ball fallback
    }

    private static void ApplyFullTutorCompatibility(PersonalInfo[] table)
    {
        for (int i = 1; i < table.Length; i++)
        {
            if (table[i] is pk3DS.Core.Structures.PersonalInfo.PersonalInfoSM sm)
            {
                for (int j = 0; j < sm.TutorFlags.Length; j++)
                    sm.TutorFlags[j] = true;
                continue;
            }

            if (table[i].SpecialTutors == null)
                continue;

            foreach (var tutorGroup in table[i].SpecialTutors)
            {
                if (tutorGroup == null)
                    continue;

                for (int j = 0; j < tutorGroup.Length; j++)
                    tutorGroup[j] = true;
            }
        }
    }

    // UPR-ZX's balanced prices, matched to the ROM's items by name (so mod-added ids are fine); unknown items keep their price.
    private string ApplyBalancedPrices()
    {
        try
        {
            var names = Config.GetText(TextName.ItemNames);
            var itemGarc = Config.GetGARCData("item");
            if (names == null || itemGarc?.Files == null) return "WARNING: the item table was not found, so prices were not balanced.";

            var idByName = new Dictionary<string, int>();
            for (int i = 1; i < names.Length; i++)
            {
                string key = MartRandomizer.NormalizeItemName(names[i]);
                if (key.Length > 0) idByName.TryAdd(key, i);
            }

            var files = itemGarc.Files;
            int changed = 0;
            foreach (var (name, price) in BalancedItemPrices.Table)
            {
                if (!idByName.TryGetValue(name, out int id) || id >= files.Length || files[id] == null) continue;
                var record = new pk3DS.Core.Structures.Item(files[id]) { BuyPrice = price * 10 };
                files[id] = record.Write();
                changed++;
            }
            itemGarc.Save();
            return $"Balanced the price of {changed} items.";
        }
        catch (Exception ex)
        {
            return "WARNING: item prices were not balanced: " + ex.Message;
        }
    }

    private string ApplyCheapRareCandies()
    {
        try
        {
            var names = Config.GetText(TextName.ItemNames);
            int candy = Array.FindIndex(names, n => string.Equals(n?.Trim(), "Rare Candy", StringComparison.OrdinalIgnoreCase));
            if (candy <= 0) return "WARNING: Rare Candy was not found in the item names, so nothing was changed.";

            // --- price ---
            int price = Math.Max(0, Settings.CheapRareCandyPrice);
            var itemGarc = Config.GetGARCData("item");
            var files = itemGarc.Files;
            if (candy >= files.Length) return $"WARNING: Rare Candy (id {candy}) is outside the item table.";

            var record = new pk3DS.Core.Structures.Item(files[candy]) { BuyPrice = price };
            files[candy] = record.Write();
            itemGarc.Save();

            // --- stocking ---
            string croPath = Path.Combine(RomFSPath, "Shop.cro");
            if (!File.Exists(croPath))
                return $"Rare Candy now costs {price}. Shop.cro was not found, so no mart was stocked.";

            byte[] cro = File.ReadAllBytes(croPath);
            var layout = MartLayout.Read(cro);
            if (!layout.Valid)
                return $"Rare Candy now costs {price}. Shop.cro's shop table could not be read, so no mart was stocked.";

            var lists = new List<int[]>();
            int stocked = 0, already = 0;
            for (int i = 0; i < layout.ShopOffsets.Length; i++)
            {
                var current = new List<int>();
                for (int k = 0; k < layout.ShopCounts[i]; k++)
                {
                    int o = layout.ShopOffsets[i] + (k * 2);
                    if (o + 1 < cro.Length) current.Add(BitConverter.ToUInt16(cro, o));
                }

                if (current.Contains(candy)) already++;
                else { current.Add(candy); stocked++; }

                lists.Add([.. current]);
            }

            if (pk3DS.Core.Modding.UhuruGuard.RefusalFor(croPath) is { } uhuruShop) return "WARNING: cheap Rare Candies skipped. " + uhuruShop;
            byte[] rebuilt = MartLayout.Rebuild(cro, lists, [], out _);
            var after = MartLayout.Read(rebuilt);
            if (!after.Valid || after.Validate(rebuilt).Count > 0)
                return $"Rare Candy now costs {price}, but the rewritten Shop.cro did not validate, so it was not saved.";

            pk3DS.Core.CTR.CROUtil.SaveCro(croPath, rebuilt);
            return $"Rare Candy now costs {price} and is stocked in {stocked} mart(s) ({already} already sold it).";
        }
        catch (Exception ex)
        {
            return $"WARNING: cheap Rare Candies could not be applied ({ex.GetType().Name}: {ex.Message}).";
        }
    }

    private List<string> InstallSelectedRecipes()
    {
        // These write the game text, so they must read the selected language, not the English copy.
        bool prev = Config.LogicInEnglish;
        Config.LogicInEnglish = false;
        try { return InstallSelectedRecipesCore(); }
        finally { Config.LogicInEnglish = prev; }
    }

    private List<string> InstallSelectedRecipesCore()
    {
        var log = new List<string>();
        try
        {
            string version = pk3DS.Core.Modding.Research.ResearchVersion.Resolve(Config);
            string battleCro = Path.Combine(RomFSPath ?? Config?.RomFS ?? "", "Battle.cro");
            if (!File.Exists(battleCro))
            {
                log.Add("WARNING: Battle.cro was not found, so no patches were installed.");
                return log;
            }

            // NOTE: a pre-expansion step was tried here (CROUtil.ExpandSegment('c', 0x10000) before
            // the install loop) to fix "reserve exhausted" refusals for large InstallPatches
            // selections. Reverted 2026-09-12 after direct testing showed it actively introduces the
            // relocation corruption that crashes the game in battle. The exact cause is still
            // unproven; see docs/uhuru/cro-growth-diagnosis.md. Do not restore blanket growth here.

            var db = pk3DS.Core.Modding.Research.ResearchDatabase.LoadEmbedded(version);
            var map = pk3DS.Core.Modding.Research.BattleMechanicMap.Build(File.ReadAllBytes(battleCro), db, battleCro);
            var book = pk3DS.Core.Modding.Research.Recipes.Discover(db, version);

            int done = 0, skipped = 0;
            bool warnedAboutSpace = false;

            // Ids this loop has already handed out, even though the id-name table on disk will not
            // show them as taken until Apply for that recipe actually returns. Without this, two
            // recipes early in a long InstallPatches list can both be offered the same "free" id if
            // GameConfig's in-memory text tables do not turn around between iterations as fast as
            // this loop does - the same reserved-set fix RunRecipeBatch uses in the Research Center,
            // here for the exact same reason: an unattended randomizer run has no one watching to
            // notice a silent collision.
            var reserved = new HashSet<int>();
            var installedNames = new List<string>();
#nullable enable
            byte[]? codeBinNow = null;
            try
            {
                string? exeFs = Config?.ExeFS;
                if (exeFs != null)
                {
                    string codePath = pk3DS.Core.CTR.ExeFS.ResolveCodeBin(exeFs);
                    if (File.Exists(codePath)) codeBinNow = File.ReadAllBytes(codePath);
                }
            }
            catch { /* best-effort; a failed read just skips the on-disk half of the check */ }
#nullable restore

            foreach (string name in Settings.InstallPatches)
            {
                var recipe = book.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
                if (recipe == null)
                {
                    log.Add($"WARNING: '{name}' is not available on this build and was skipped.");
                    skipped++;
                    continue;
                }

                // PC Anywhere and Move Relearner Replaces Cafe each overwrite LIVE pristine code.bin
                // functions at their own injection site (confirmed: neither's trampoline lands in
                // free space), so each corrupts the base game even installed completely alone -
                // observed as Evolution-sequence crashes. Checked unconditionally, before the
                // pairwise conflict below.
                if (pk3DS.Core.Modding.Research.RecipeConflicts.TryFindUnsafe(name, out string unsafeReason))
                {
                    log.Add($"WARNING: '{name}' was skipped - unsafe on its own: {unsafeReason}");
                    skipped++;
                    continue;
                }

                // A recipe can pass every byte-range/branch-target check on its own and still corrupt
                // a sibling that's already installed, if it patches the body of a vanilla function the
                // sibling calls into by address (see RecipeConflicts - confirmed for PC Anywhere +
                // Move Relearner Replaces Cafe, which together crash the Bag). Checked against names
                // actually installed so far this run AND the current on-disk code.bin (catches the
                // other side having been installed manually before this randomizer run), so installing
                // just one side of a known-bad pair is never blocked by the other merely being requested.
                if (pk3DS.Core.Modding.Research.RecipeConflicts.TryFindConflict(name, installedNames, codeBinNow, out string conflictReason))
                {
                    log.Add($"WARNING: '{name}' was skipped - {conflictReason}");
                    skipped++;
                    continue;
                }

                // Ids for anything that claims a slot. Shared with the Research Center so an
                // unattended install places things exactly where the editor would have.
                var problems = new List<string>();
                var values = pk3DS.Core.Modding.Research.RecipeIdAllocator.AssignIds(recipe, Config, problems, reserved);
                if (problems.Count > 0)
                {
                    log.Add($"WARNING: '{name}' was skipped - {problems[0]}.");
                    skipped++;
                    continue;
                }

                var plan = pk3DS.Core.Modding.Research.RecipeInstaller.Plan(recipe, Config, battleCro, db, map, values);
                if (!plan.Ok)
                {
                    log.Add($"WARNING: '{name}' was refused: " +
                            (plan.Describe().Split('\n').LastOrDefault(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase))?.Trim()
                             ?? "see the Research Center for details"));
                    skipped++;
                    continue;
                }

                var applied = pk3DS.Core.Modding.Research.RecipeInstaller.Apply(recipe, Config, battleCro, db, map, values);
                if (applied.Ok)
                {
                    done++;
                    installedNames.Add(name);
                }
                else
                {
                    skipped++;
                    var errors = applied.Describe().Split('\n')
                        .Where(l => l.Contains("ERROR", StringComparison.OrdinalIgnoreCase))
                        .Select(l => l.Replace("ERROR:", "").Trim())
                        .Where(l => l.Length > 0)
                        .ToList();
                    string why = errors.FirstOrDefault();
                    log.Add($"WARNING: '{name}' was not installed" + (why != null ? $": {why}" : "."));

                    bool spaceProblem = why != null &&
                        (why.Contains("reserve exhausted", StringComparison.OrdinalIgnoreCase) ||
                         why.Contains("structural verification", StringComparison.OrdinalIgnoreCase));
                    if (spaceProblem && !warnedAboutSpace)
                    {
                        warnedAboutSpace = true;
                        log.Add("NOTE: Battle.cro is out of room for more item packages (a stock one fits about four). " +
                                "Installing them one at a time does not help - enable Options: Allow code.bin and CRO growth to expand its code segment.");
                    }
                }

                // The map describes the binary as it was, so it is rebuilt between recipes; the
                // next one has to see what the last one wrote.
                if (applied.Ok && File.Exists(battleCro))
                    map = pk3DS.Core.Modding.Research.BattleMechanicMap.Build(File.ReadAllBytes(battleCro), db, battleCro);
            }

            log.Add($"Patches installed: {done} of {Settings.InstallPatches.Count}" +
                    (skipped > 0 ? $" ({skipped} skipped)" : "") + ".");
        }
        catch (Exception ex)
        {
            log.Add($"WARNING: patches could not be installed ({ex.GetType().Name}: {ex.Message}).");
        }
        return log;
    }

    private bool ApplyExpMultiplierShared(int multiplier, List<string> log)
    {
        if (multiplier < 1 || multiplier > 255) return false;
        if (_codeBin == null || _codeBin.Length < 0x100000)
        {
            log?.Add("WARNING: code.bin not loaded; EXP multiplier patch skipped.");
            return false;
        }
        return ApplyExpMultiplier(_codeBin, Config, multiplier, log, markDirty: () => _codeBinDirty = true);
    }

    public static bool ApplyExpMultiplier(GameConfig config, int multiplier, List<string> log)
    {
        if (config == null || multiplier < 1 || multiplier > 255) return false;
        string codePath = pk3DS.Core.CTR.ExeFS.ResolveCodeBin(config.ExeFS);
        if (string.IsNullOrEmpty(codePath) || !File.Exists(codePath))
        {
            log?.Add("WARNING: ExeFS/code.bin not found; EXP multiplier patch skipped.");
            return false;
        }
        if (pk3DS.Core.Modding.UhuruGuard.RefusalFor(codePath) is { } uhuruExp)
        {
            log?.Add("WARNING: EXP multiplier skipped. " + uhuruExp);
            return false;
        }
        byte[] code = File.ReadAllBytes(codePath);
        bool ok = ApplyExpMultiplier(code, config, multiplier, log, markDirty: null);
        if (ok) File.WriteAllBytes(codePath, code);
        return ok;
    }

    private static bool ApplyExpMultiplier(byte[] code, GameConfig config, int multiplier, List<string> log, Action markDirty)
    {
        string v = pk3DS.Core.Modding.Research.ResearchVersion.Resolve(config);
        int hookOfs;
        if (v == "US")
            hookOfs = 0x3AB188;
        else if (v == "UM")
            hookOfs = 0x3AB190;
        else
        {
            log?.Add($"WARNING: EXP Multiplier patch is not supported for {v}.");
            return false;
        }

        byte multByte = (byte)multiplier;
        byte[] payloadBytes = [
            0xB2, 0x02, 0xD0, 0xE1,     // ldrh r0, [r0, #0x2b2]
            0x02, 0x40, 0x2D, 0xE9,     // push {r1, lr}
            multByte, 0x10, 0xA0, 0xE3, // mov r1, #multiplier
            0x90, 0x01, 0x00, 0xE0,     // mul r0, r0, r1
            0x02, 0x80, 0xBD, 0xE8      // pop {r1, pc}
        ];

        // The one allocator picks the place (first-fit in .text; on Uhuru it keeps out of Uhuru's code).
        var grant = pk3DS.Core.Modding.Research.CodeSpaceAllocator.ForCodeBin(code).Allocate(payloadBytes.Length, "EXP multiplier");
        int payloadOfs = grant.Success ? (int)grant.Offset : -1;

        if (payloadOfs < 0 || hookOfs + 4 > code.Length || payloadOfs + payloadBytes.Length > code.Length)
        {
            log?.Add("WARNING: code.bin has no free space for EXP multiplier payload.");
            return false;
        }

        // Encode BL from hook to the dynamically chosen payload address.
        uint blInst = pk3DS.Core.Modding.CodeBinPatcher.SynthesizeBranch((uint)hookOfs, (uint)payloadOfs, link: true);
        byte[] branchBytes = BitConverter.GetBytes(blInst);

        Array.Copy(branchBytes, 0, code, hookOfs, 4);
        Array.Copy(payloadBytes, 0, code, payloadOfs, payloadBytes.Length);
        markDirty?.Invoke();
        log?.Add($"EXP Multiplier: {multiplier}x applied at 0x{payloadOfs:X} in code.bin.");
        return true;
    }

    private string InstallTypeEffectiveness()
    {
        try
        {
            byte[] code = _codeBin;
            if (code == null || code.Length == 0)
                return "WARNING: code.bin was not loaded, so the type chart was not changed.";

            int offset = TypeEffectivenessTable.Locate(code);
            if (offset < 0)
                return "WARNING: the type chart could not be found in code.bin, so it was not changed.";

            var original = TypeEffectivenessTable.Read(code, offset);
            var log = new List<string>();
            var updated = TypeEffectivenessRandomizer.Apply(
                original, Settings.TypeEffectivenessMode,
                Settings.TypeEffectivenessAddRandomImmunities, log);

            var problems = updated.Validate();
            if (problems.Count > 0)
                return $"WARNING: the new type chart was rejected ({problems[0]}); nothing was changed.";

            updated.WriteTo(code, offset);
            _codeBinDirty = true;

            return log.Count > 0 ? log[0] : "Type chart rewritten.";
        }
        catch (Exception ex)
        {
            return $"WARNING: the type chart could not be changed ({ex.GetType().Name}: {ex.Message}).";
        }
    }

    private string InstallLevelCaps()
    {
        try
        {
            string croDir = !string.IsNullOrWhiteSpace(RomFSPath) ? RomFSPath : (Config?.RomFS ?? "");
            string croPath = Path.Combine(croDir, "Battle.cro");

            if (!File.Exists(croPath))
                return "WARNING: Battle.cro was not found, so level caps were not installed.";

            byte[] cro = File.ReadAllBytes(croPath);
            // Use the shared code.bin buffer rather than reading from disk independently.
            byte[] code = _codeBin;

            bool ultraMoon = string.Equals(
                pk3DS.Core.Modding.Research.ResearchVersion.Resolve(Config), "UM", StringComparison.OrdinalIgnoreCase);

            var stock = pk3DS.Core.Modding.Research.LevelCapTable.Default(ultraMoon);
            pk3DS.Core.Modding.Research.LevelCapTable table;

            if (Settings.LevelCapCaps is { Count: > 0 } caps && caps.Count == stock.Entries.Count)
            {
                for (int i = 0; i < caps.Count; i++)
                    stock.Entries[i] = stock.Entries[i] with { Cap = (byte)Math.Clamp(caps[i], 1, pk3DS.Core.Modding.Research.LevelCapTable.HardCeiling) };
                table = stock;
            }
            else if (Settings.LevelCapMatchTrainers)
            {
                var levels = pk3DS.Core.Modding.Research.TrainerLevelSampler.Collect(Config);
                table = pk3DS.Core.Modding.Research.LevelCapPresets.BuildFromTrainerLevels(
                    levels, (byte)Settings.LevelCapFinal, ultraMoon);
            }
            else
            {
                table = pk3DS.Core.Modding.Research.LevelCapPresets.Build(Settings.LevelCapShift, (byte)Settings.LevelCapFinal, ultraMoon);
            }
            pk3DS.Core.Modding.Research.LevelCapSettings.Table = table;

            if (code != null && !pk3DS.Core.Modding.Research.CodeSpaceBudget.Measure(code).Fits(pk3DS.Core.Modding.Research.CodeSpaceBudget.LevelCapBytes))
            {
                return "WARNING: " + pk3DS.Core.Modding.Research.CodeSpaceBudget.ExplainShortfall(
                    code, pk3DS.Core.Modding.Research.CodeSpaceBudget.LevelCapBytes, "Level caps");
            }

            if (pk3DS.Core.Modding.UhuruGuard.RefusalFor(croPath) is { } uhuruCap) return "WARNING: level caps skipped. " + uhuruCap;
            var sites = pk3DS.Core.Modding.Research.LevelCapPatch.Install(cro, code, table);
            if (sites.Count == 0)
                return "WARNING: no level cap hook site was found, so nothing was installed.";

            pk3DS.Core.CTR.CROUtil.SaveCro(croPath, cro);
            if (code != null) _codeBinDirty = true;

            return $"Level caps installed: {sites.Count} site(s), {table.Entries.Count} checkpoints, final cap {Settings.LevelCapFinal}.";
        }
        catch (Exception ex)
        {
            return $"WARNING: level caps could not be installed ({ex.GetType().Name}: {ex.Message}).";
        }
    }

    private ushort[] RandomizeTMMoveTable()
    {
        LastTMError = null;
        byte[] code = _codeBin;
        // Uhuru: EnsureCodeBin refuses the shared (writable) buffer, but the TM table is still read for trainer movesets.
        bool readOnly = code == null && pk3DS.Core.Modding.UhuruGuard.Active && File.Exists(_codeBinPath);
        if (readOnly) code = File.ReadAllBytes(_codeBinPath);
        if (code == null || code.Length < 0x100000)
        {
            if (Settings.ExpandTMs) LastTMError = "TM expansion skipped: code.bin is missing or too small.";
            return null;
        }

        var t = pk3DS.Core.Modding.TMTable.Locate(code, out string err);
        if (t == null)
        {
            LastTMError = err;
            return null;
        }

        ushort[] tmlist = t.ReadMoves(code);
        _lastTMItems = t.ReadItems(code);
        if (readOnly)
        {
            if (Settings.ExpandTMs)
                LastTMError = "TM expansion skipped on Uhuru: the TM table is read-only here.";
            // Randomizing is allowed on Uhuru: it only rewrites the TM table, and the write is refused if it touches Uhuru's own code.
            if (Settings.TMHMMovesMode == 0)
                return tmlist;
        }
        ushort[] tmOriginal = (ushort[])tmlist.Clone();
        if (Settings.TMHMMovesMode == 0 && !Settings.ExpandTMs)
            return tmlist;

        // The pool the TM slots are drawn from. Expansion's new slots draw from the same pool.
        List<int> pool;
        if (Settings.TMHMMovesMode > 0)
        {
            var moveNames = Config.GetText(TextName.MoveNames);
            int maxMoveID = Config.Info.MaxMoveID;

            List<int> validMoves;
            if (Settings.CompetitiveRandomizer)
            {
                validMoves = Enumerable.Range(1, Math.Min(maxMoveID, moveNames.Length - 1))
                    .Where(m => Legal.IsUsableMove(m, moveNames) &&
                                (Competitive.CompetitiveDatabase.CompetitiveMoves.Contains(moveNames[m]) ||
                                 Competitive.CompetitiveDatabase.SituationalMoves.Contains(moveNames[m])))
                    .Distinct()
                    .ToList();
            }
            else
            {
                validMoves = Enumerable.Range(1, Math.Min(maxMoveID, moveNames.Length - 1))
                    .Where(m => Legal.IsUsableMove(m, moveNames))
                    .Distinct()
                    .ToList();

                if (Settings.TMHMMovesMode == 2)
                {
                    HashSet<int> banned = [12, 32, 90, 105, 166, 329, 462, 479];
                    validMoves = validMoves.Where(m => !banned.Contains(m)).ToList();
                }
            }

            if (validMoves.Count < t.Count)
            {
                var fallbackMoves = Enumerable.Range(1, Math.Min(maxMoveID, moveNames.Length - 1))
                    .Where(m => Legal.IsUsableMove(m, moveNames) && !validMoves.Contains(m))
                    .Distinct()
                    .ToList();
                Util.Shuffle(fallbackMoves);
                validMoves.AddRange(fallbackMoves.Take(t.Count - validMoves.Count));
            }

            if (validMoves.Count > 0)
            {
                Util.Shuffle(validMoves);
                for (int i = 0; i < t.Count; i++)
                {
                    tmlist[i] = (ushort)validMoves[i % validMoves.Count];
                }
                if (Settings.TMForcePercentGoodMoves)
                    MoveInfoRandomizer.ForceGood(tmlist, validMoves, Config.Moves, Settings.TMForcePercentGoodMovesValue, Util.Rand);
            }
            pool = validMoves;

            ushort[] tmItems = t.ReadItems(code);
            t.Write(code, tmlist, tmItems);
            SyncTMDescriptions(tmItems, tmlist, tmOriginal);
            if (readOnly)
            {
                // Uhuru: same in-place write the TM editor uses (same size, must miss every Uhuru code region).
                if (!pk3DS.Core.Modding.BinaryWriteGuard.TryWrite(_codeBinPath, code, "Randomize TM moves", $"{t.Count} TM slots", uhuruDiffChecked: true))
                {
                    LastTMError = "TM move randomization refused or declined on Uhuru; the TMs were left as they were.";
                    return tmOriginal;
                }
            }
            else
            {
                _codeBinDirty = true;
            }
        }
        else
        {
            // Mode 0 is "Unchanged": the vanilla 100 stay put (shuffling them used to re-point every
            // species' TM compatibility bits at different moves); only the new slots are filled.
            var moveNames = Config.GetText(TextName.MoveNames);
            int maxMoveID = Config.Info.MaxMoveID;
            pool = Enumerable.Range(1, Math.Min(maxMoveID, moveNames.Length - 1))
                .Where(m => Legal.IsUsableMove(m, moveNames))
                .Distinct()
                .ToList();
        }

        if (!Settings.ExpandTMs || readOnly)
            return tmlist;
        if (t.Layout != pk3DS.Core.Modding.TMTable.Kind.Stock)
        {
            LastTMError = $"TM expansion skipped: the TM table is already expanded ({t.Count} TMs).";
            return tmlist;
        }

        // The new TMs take moves from the same pool, skipping the ones the table already holds.
        int target = pk3DS.Core.Modding.TMExpansion.EffectiveMax; // 104 while passive abilities own TM bits 104-127
        int need = target - t.Count;
        if (need <= 0) { LastTMError = $"TM expansion skipped: the TM table already holds {t.Count} TMs, the most allowed right now ({target})."; return tmlist; }
        var used = new HashSet<int>(tmlist.Select(m => (int)m));
        var fresh = pool.Where(m => !used.Contains(m)).ToList();
        if (fresh.Count < need)
        {
            LastTMError = $"TM expansion skipped: {fresh.Count} unused moves in the pool, {need} needed.";
            return tmlist;
        }
        Util.Shuffle(fresh);
        ushort[] newMoves = fresh.Take(need).Select(m => (ushort)m).ToArray();

        byte[] expanded = pk3DS.Core.Modding.Research.ExpandedTMItems.ExpandCode(
            Config, code, target, newMoves, out ushort[] newItemIds, out string error);
        if (expanded == null)
        {
            LastTMError = "TM expansion skipped: " + error;
            return tmlist;
        }

        // ExpandCode returns a fresh buffer of the same length; copy it over the shared one.
        if (_codeBin.Length == expanded.Length) Array.Copy(expanded, _codeBin, expanded.Length);
        else _codeBin = expanded;
        _codeBinDirty = true;
        _pendingTMItemIds = newItemIds;
        _pendingTMMoves = newMoves;
        _pendingTMFirstSlot = t.Count;

        return tmlist.Concat(newMoves).ToArray();
    }

    public string LastTMError { get; private set; }

    private ushort[] _lastTMItems;

    private static bool IsBlankDescription(string t)
    {
        if (t == null) return true;
        string x = t.Replace("\\n", "").Replace("\n", "").Replace("\r", "").Trim();
        return x.Length == 0 || x == "-";
    }

    // Gen 9 moves the Expansion adds without any description (the five "-torque" moves: Blazing, Wicked, Noxious, Combat, Magical).
    // They get a short text, and any TM that teaches a move whose description is empty copies it from the move.
    private static readonly (int Id, string Es, string En)[] MissingMoveTexts =
    [
        (896, "El Pokémon acelera y embiste al objetivo\\ncon un torrente de llamas. Puede causar\\nquemaduras.", "The user revs its engine and rams the target\\nwith a torrent of flame. May burn the target."),
        (897, "El Pokémon acelera y embiste al objetivo\\ncon una fuerza siniestra. Puede dormir al\\nobjetivo.", "The user revs its engine and rams the target\\nwith wicked power. May put the target to sleep."),
        (898, "El Pokémon acelera y embiste al objetivo\\ncon un torrente de veneno. Puede\\nenvenenarlo.", "The user revs its engine and rams the target\\nwith a torrent of poison. May poison the target."),
        (899, "El Pokémon acelera y embiste al objetivo\\ncon energía de combate. Puede paralizarlo.", "The user revs its engine and rams the target\\nwith fighting energy. May paralyze the target."),
        (900, "El Pokémon acelera y embiste al objetivo\\ncon un poder mágico. Puede confundirlo.", "The user revs its engine and rams the target\\nwith magical power. May confuse the target."),
    ];

    private void FillMissingMoveDescriptions(ushort[] tmMoves)
    {
        try
        {
            string[] moveFlavor = Config.GetText(TextName.MoveFlavor);
            if (moveFlavor == null || moveFlavor.Length == 0) return;
            bool movesChanged = false;
            bool spanish = Config.Language == 6;
            foreach (var (id, es, en) in MissingMoveTexts)
            {
                if (id >= moveFlavor.Length || !IsBlankDescription(moveFlavor[id])) continue;
                moveFlavor[id] = spanish ? es : en;
                movesChanged = true;
            }
            if (movesChanged)
            {
                Config.SetText(TextName.MoveFlavor, moveFlavor);
                Config.SaveText(TextName.MoveFlavor);
            }

            if (tmMoves == null || _lastTMItems == null) return;
            string[] flavor = Config.GetText(TextName.ItemFlavor);
            if (flavor == null) return;
            bool itemsChanged = false;
            for (int i = 0; i < _lastTMItems.Length && i < tmMoves.Length; i++)
            {
                int item = _lastTMItems[i], mv = tmMoves[i];
                if (item <= 0 || item >= flavor.Length || mv <= 0 || mv >= moveFlavor.Length) continue;
                if (!IsBlankDescription(flavor[item]) || IsBlankDescription(moveFlavor[mv])) continue;
                flavor[item] = moveFlavor[mv];
                itemsChanged = true;
            }
            if (itemsChanged)
            {
                Config.SetText(TextName.ItemFlavor, flavor);
                Config.SaveText(TextName.ItemFlavor);
            }
        }
        catch (Exception)
        {
            // Descriptions are cosmetic: a failure here must not stop the randomization.
        }
    }

    // A TM's bag description is the text of the move it taught originally; copy the new move's description over it.
    private void SyncTMDescriptions(ushort[] items, ushort[] moves, ushort[] before)
    {
        try
        {
            string[] flavor = Config.GetText(TextName.ItemFlavor);
            string[] moveFlavor = Config.GetText(TextName.MoveFlavor);
            if (flavor == null || moveFlavor == null) return;
            bool changed = false;
            for (int i = 0; i < items.Length && i < moves.Length; i++)
            {
                if (before != null && i < before.Length && before[i] == moves[i]) continue;
                if (items[i] <= 0 || items[i] >= flavor.Length || moves[i] <= 0 || moves[i] >= moveFlavor.Length) continue;
                flavor[items[i]] = moveFlavor[moves[i]];
                changed = true;
            }
            if (changed)
            {
                Config.SetText(TextName.ItemFlavor, flavor);
                Config.SaveText(TextName.ItemFlavor);
            }
        }
        catch (Exception)
        {
            // Descriptions are cosmetic: a failure here must not stop the randomization.
        }
    }

    // Finds which ability slot (1, 2, or 3=Hidden) holds the given ability ID on this species,
    // or 0 if none of its slots do.
    private static int FindAbilitySlot(PersonalInfo pi, int abilityId)
    {
        if (pi?.Abilities == null || abilityId <= 0) return 0;
        for (int i = 0; i < pi.Abilities.Length && i < 3; i++)
        {
            if (pi.Abilities[i] == abilityId) return i + 1;
        }
        return 0;
    }

    // Picks moves for variety, not strength: at least one damaging move when there is one, then a weighted draw where damaging
    // moves count double and STAB another 1.5x. Power is never compared, so a Lv 40 team is not all its biggest hits.
    // How often each move has been handed out in this run, so moves every Pokemon learns early (Work Up, Substitute...)
    // do not dominate: a move used more than the average move gets a smaller weight.
    private readonly Dictionary<int, int> _trainerMoveUse = [];
    private int _trainerMoveUseTotal;

    private List<int> PickVariedMoves(List<int> pool, int count, int[] types, List<int> already)
    {
        var result = new List<int>(already);
        var remaining = pool.Where(m => !result.Contains(m)).ToList();
        bool Damaging(int m) => Config.Moves[m].Power > 0;
        double Weight(int m)
        {
            double w = Damaging(m) ? (types.Contains(Config.Moves[m].Type) ? 3.0 : 2.0) : 1.0;
            if (_trainerMoveUseTotal > 40 && _trainerMoveUse.Count > 0)
            {
                double mean = (double)_trainerMoveUseTotal / _trainerMoveUse.Count;
                _trainerMoveUse.TryGetValue(m, out int use);
                w /= 1.0 + (use / mean); // never used: x1, average: x0.5, 4x the average: x0.2
            }
            return w;
        }

        while (result.Count < count && remaining.Count > 0)
        {
            bool needDamage = !result.Any(Damaging) && remaining.Any(Damaging);
            var cands = needDamage ? remaining.Where(Damaging).ToList() : remaining;
            double roll = Util.Rand.NextDouble() * cands.Sum(Weight);
            int pick = cands[^1];
            foreach (int m in cands)
            {
                roll -= Weight(m);
                if (roll <= 0) { pick = m; break; }
            }
            result.Add(pick);
            remaining.Remove(pick);
            _trainerMoveUse[pick] = _trainerMoveUse.GetValueOrDefault(pick) + 1;
            _trainerMoveUseTotal++;
        }
        return result;
    }

    // Every usable level-up move the Pokemon has learned by `level` (empty when its learnset cannot be read).
    private HashSet<int> LevelLearnableMoves(int species, int form, int level)
    {
        var result = new HashSet<int>();
        try
        {
            int idx = Config.Personal.GetFormIndex(species, form);
            if (idx < 0 || Config.Learnsets == null || idx >= Config.Learnsets.Length) return result;
            var set = Config.Learnsets[idx];
            if (set?.Moves == null || set.Levels == null) return result;

            string[] moveNames = Config.GetText(TextName.MoveNames);
            for (int i = 0; i < set.Moves.Length && i < set.Levels.Length; i++)
            {
                int m = set.Moves[i];
                if (set.Levels[i] > level || m <= 0 || m >= Config.Moves.Length) continue;
                if (Legal.IsUsableMove(m, moveNames)) result.Add(m);
            }
        }
        catch
        {
            result.Clear();
        }
        return result;
    }

    // Keeps the moves the slot already has when they are level-up moves available at its level; anything else (a move it only
    // learns later, or by TM / tutor / egg) is replaced from what it does know, strongest first (STAB counts 1.5x).
    private void ConstrainMovesToLevel(TrainerPoke7 pk)
    {
        var allowed = LevelLearnableMoves(pk.Species, pk.Form, pk.Level);
        if (allowed.Count == 0 || pk.Moves == null) return;

        var current = (int[])pk.Moves.Clone();
        var kept = new List<int>();
        foreach (int m in current)
            if (m > 0 && allowed.Contains(m) && !kept.Contains(m)) kept.Add(m);
        if (kept.Count == current.Count(m => m > 0) && kept.Count == current.Length) return; // nothing to fix

        kept = PickVariedMoves(allowed.ToList(), current.Length, TypeRestrictions.TypesOf(Config, pk.Species), kept);

        var result = new int[current.Length];
        for (int i = 0; i < kept.Count && i < result.Length; i++) result[i] = kept[i];
        pk.Moves = result;
    }

    // Four moves from the Pokemon's own learnset, limited to what it learns by `level`: its three best damaging moves
    // (power x accuracy, STAB counts 1.5x) and one more at random. null when the learnset has nothing usable.
    private int[] LevelAppropriateMoves(int species, int form, int level)
    {
        try
        {
            int idx = Config.Personal.GetFormIndex(species, form);
            if (idx < 0 || Config.Learnsets == null || idx >= Config.Learnsets.Length) return null;
            var set = Config.Learnsets[idx];
            if (set?.Moves == null || set.Levels == null) return null;

            var all = Config.Moves;
            string[] moveNames = Config.GetText(TextName.MoveNames);
            var known = new List<int>();
            for (int i = 0; i < set.Moves.Length && i < set.Levels.Length; i++)
            {
                int m = set.Moves[i];
                if (set.Levels[i] > level || m <= 0 || m >= all.Length || known.Contains(m)) continue;
                if (!Legal.IsUsableMove(m, moveNames)) continue;
                known.Add(m);
            }
            if (known.Count == 0) return null;

            var result = new int[4];
            if (known.Count <= 4)
            {
                known.CopyTo(result);
                return result;
            }

            var picked = PickVariedMoves(known, 4, TypeRestrictions.TypesOf(Config, species), new List<int>());
            picked.CopyTo(result);
            return result;
        }
        catch
        {
            return null;
        }
    }

    // Base-stat ceiling for a trainer slot of this level: ~330 at Lv 5, 420 at Lv 20, 540 at Lv 40, none from Lv 65.
    private static int TrainerBstCeiling(int level, bool boss) =>
        level >= 65 ? int.MaxValue : 300 + (6 * level) + (boss ? 20 : 0);

    private int BalanceTrainerSpecies(SpeciesRandomizer rand, int species, int level, bool boss, int theme,
                                      HashSet<int> placed, HashSet<int> legendary)
    {
        int ceiling = TrainerBstCeiling(level, boss);
        bool Fits(int s)
        {
            if (s <= 0 || s >= Config.Personal.Table.Length) return false;
            var pi = Config.Personal[s];
            if (pi == null || pi.BST > ceiling) return false;
            return !(legendary.Contains(s) && level < Settings.TrainerBalancedLegendLevel);
        }

        if (Fits(species)) return species;

        var pool = rand.AllowedSpecies.Where(Fits).ToList();
        if (pool.Count == 0) return species;

        // Keep the rules the run already asked for, as far as the pool allows.
        if (Settings.ForceFullyEvolvedAtLevel && level >= Settings.ForceFullyEvolvedLevel)
        {
            var finals = pool.Where(s => GetFinalEvolution(s) == s).ToList();
            if (finals.Count > 0) pool = finals;
        }
        if (theme >= 0)
        {
            var typed = pool.Where(s => TypeRestrictions.TypesOf(Config, s).Contains(theme)).ToList();
            if (typed.Count > 0) pool = typed;
        }
        if (Settings.TrainerAvoidDuplicates)
        {
            var fresh = pool.Where(s => !placed.Contains(s)).ToList();
            if (fresh.Count > 0) pool = fresh;
        }
        // Stay near the ceiling so the swap is not always a weakling.
        if (ceiling != int.MaxValue)
        {
            int floor = ceiling * 3 / 4;
            var strong = pool.Where(s => Config.Personal[s].BST >= floor).ToList();
            if (strong.Count > 0) pool = strong;
        }
        return pool[Util.Rand.Next(pool.Count)];
    }

    // Move power allowed at this level: ~48 at Lv 5, 80 at Lv 25, 120 at Lv 50, no limit from Lv 70.
    private void CapTrainerMoves(TrainerPoke7 pk, HashSet<int> legal)
    {
        if (pk.Level >= 70 || pk.Moves == null || legal == null || legal.Count == 0) return;
        int cap = 40 + (int)(1.6 * pk.Level);
        var moves = Config.Moves;
        string[] moveNames = Config.GetText(TextName.MoveNames);
        int[] ohko = [12, 32, 90, 329]; // Guillotine, Horn Drill, Fissure, Sheer Cold: Power 0 in the data, so counted as the strongest
        int PowerOf(int m) => m <= 0 || m >= moves.Length ? 0 : Array.IndexOf(ohko, m) >= 0 ? 999 : moves[m].Power;

        var current = (int[])pk.Moves.Clone();
        var types = TypeRestrictions.TypesOf(Config, pk.Species);
        bool changed = false;
        for (int i = 0; i < current.Length; i++)
        {
            int m = current[i];
            if (m <= 0 || PowerOf(m) <= cap) continue;

            var cands = legal.Where(c => c > 0 && c < moves.Length && Legal.IsUsableMove(c, moveNames)
                                         && PowerOf(c) > 0 && PowerOf(c) <= cap && Array.IndexOf(current, c) < 0).ToList();
            if (cands.Count == 0)
            {
                // Nothing weak enough among the learnable moves: take the weakest damaging one rather than keep the strong move.
                int weakest = legal.Where(c => c > 0 && c < moves.Length && Legal.IsUsableMove(c, moveNames)
                                               && PowerOf(c) > 0 && Array.IndexOf(current, c) < 0)
                                   .Select(c => PowerOf(c)).DefaultIfEmpty(0).Min();
                if (weakest <= 0 || weakest >= PowerOf(m)) continue;
                cands = legal.Where(c => c > 0 && c < moves.Length && Legal.IsUsableMove(c, moveNames)
                                         && PowerOf(c) == weakest && Array.IndexOf(current, c) < 0).ToList();
                if (cands.Count == 0) continue;
                current[i] = cands[Util.Rand.Next(cands.Count)];
                changed = true;
                continue;
            }

            var decent = cands.Where(c => PowerOf(c) * 10 >= cap * 6).ToList();
            if (decent.Count > 0) cands = decent;
            var stab = cands.Where(c => types.Contains(moves[c].Type)).ToList();
            if (stab.Count > 0) cands = stab;
            current[i] = cands[Util.Rand.Next(cands.Count)];
            changed = true;
        }
        if (changed) pk.Moves = current;
    }

    public ushort GetFinalEvolution(int species)
    {
        if (species <= 0) return 1;

        var legendarySet = Legal.GetLegendaryAndMythicalSet();
        if (legendarySet.Contains(species)) return (ushort)species;

        var finalEvos = Config?.Generation == 6 ? Legal.FinalEvolutions_6 : Legal.FinalEvolutions_7;
        if (finalEvos.Contains(species)) return (ushort)species;

        if (Config?.Evolutions != null && species < Config.Evolutions.Length)
        {
            var evoSet = Config.Evolutions[species];
            bool hasValidEvolutions = evoSet?.PossibleEvolutions != null &&
                evoSet.PossibleEvolutions.Any(e => e.Species > 0 && e.Species != species && e.Method > 0);

            if (!hasValidEvolutions)
                return (ushort)species;

            int current = species;
            var visited = new HashSet<int> { current };

            while (current < Config.Evolutions.Length)
            {
                if (finalEvos.Contains(current) || legendarySet.Contains(current))
                    return (ushort)current;

                var curEvoSet = Config.Evolutions[current];
                if (curEvoSet?.PossibleEvolutions == null) break;

                var evo = curEvoSet.PossibleEvolutions.FirstOrDefault(e => e.Species > 0 && e.Species != current && e.Method > 0);
                if (evo == null || visited.Contains(evo.Species)) break;

                current = evo.Species;
                visited.Add(current);
            }
            if (current > 0) return (ushort)current;
        }

        // If species is beyond the vanilla range and has no evolution entry, it is standalone/final
        if (species > 807) return (ushort)species;

        // Deterministic fallback: map to a final evolution species from the game's final evolution list
        int idx = Math.Abs(species * 37) % finalEvos.Length;
        return (ushort)finalEvos[idx];
    }
}
