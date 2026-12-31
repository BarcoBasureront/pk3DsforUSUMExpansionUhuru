using System;
using System.IO;
using System.Linq;
using pk3DS.Core.CTR;
using pk3DS.Core.Structures.PersonalInfo;
using pk3DS.Core.Structures;
using pk3DS.Core.Modding;

namespace pk3DS.Core;

public class GameConfig
{
    public static bool ExpandedAbilities { get; set; } = false;

    public static string TrySetPassiveAbilities(bool on) => PassiveGuard.TrySet(on, ExpandedAbilities);

    public static string TrySetExpandedAbilities(bool on)
    {
        if (PassiveGuard.RefuseExpanded(on) is { } why) return why;
        ExpandedAbilities = on;
        return null;
    }

    public static bool AllowGrowth { get; set; } = false;
    private const int FILECOUNT_XY = 271;
    private const int FILECOUNT_ORASDEMO = 301;
    private const int FILECOUNT_ORAS = 299;
    private const int FILECOUNT_SMDEMO = 239;
    private const int FILECOUNT_SM = 311;
    private const int FILECOUNT_USUM = 333;
    public readonly GameVersion Version = GameVersion.Invalid;

    public GARCReference[] Files { get; private set; }
    public TextVariableCode[] Variables { get; private set; }
    public TextReference[] GameText { get; private set; }
    public GameInfo Info { get; private set; }

    public bool RemapCharacters { get; set; } = false;

    public GameConfig(int fileCount)
    {
        GameVersion game = fileCount switch
        {
            FILECOUNT_XY => GameVersion.XY,
            FILECOUNT_ORASDEMO => GameVersion.ORASDEMO,
            FILECOUNT_ORAS => GameVersion.ORAS,
            FILECOUNT_SMDEMO => GameVersion.SMDEMO,
            FILECOUNT_SM => GameVersion.SM,
            FILECOUNT_USUM => GameVersion.USUM,
            _ => GameVersion.Invalid,
        };
        if (game == GameVersion.Invalid)
            return;

        Version = game;
    }

    public GameConfig(GameVersion game)
    {
        Version = game;
    }

    private void GetGameData(GameVersion game)
    {
        switch (game)
        {
            case GameVersion.XY:
                Files = GARCReference.GARCReference_XY;
                Variables = TextVariableCode.VariableCodes_XY;
                GameText = TextReference.GameText_XY;
                break;

            case GameVersion.ORASDEMO:
            case GameVersion.ORAS:
                Files = GARCReference.GARCReference_AO;
                Variables = TextVariableCode.VariableCodes_AO;
                GameText = TextReference.GameText_AO;
                break;

            case GameVersion.SMDEMO:
                Files = GARCReference.GARCReference_SMDEMO;
                Variables = TextVariableCode.VariableCodes_SM;
                GameText = TextReference.GameText_SMDEMO;
                break;
            case GameVersion.SN:
            case GameVersion.MN:
            case GameVersion.SM:
                Files = GARCReference.GARCReference_SN;
                if (new FileInfo(Path.Combine(RomFS, GetGARCFileName("encdata"))).Length == 0)
                    Files = GARCReference.GARCReference_MN;
                Variables = TextVariableCode.VariableCodes_SM;
                GameText = TextReference.GameText_SM;
                break;
            case GameVersion.US:
            case GameVersion.UM:
            case GameVersion.USUM:
                // game == UM is the only authoritative signal here; the path check only runs
                // for the ambiguous GameVersion.USUM case and is a best-effort fallback, not a
                // real version detection - there is no verified in-file byte signature that
                // distinguishes a US ROM dump from a UM one, so callers that actually know the
                // version should pass GameVersion.US/UM explicitly rather than relying on this.
                bool isUM = (game == GameVersion.UM) || LooksLikeUltraMoonPath(RomFS);
                Files = isUM ? GARCReference.GARCReference_UM : GARCReference.GARCReference_US;
                Variables = TextVariableCode.VariableCodes_SM;
                GameText = TextReference.GameText_USUM;
                break;
        }
    }

    public void Initialize(string romFSpath, string exeFSpath, int lang)
    {
        RomFS = romFSpath;
        ExeFS = exeFSpath;
        Language = lang;
        _englishItems = null;
        GetGameData(Version);
        InitializeAll();
    }

    public void InitializeAll()
    {
        bool passivesAtBuild = PassiveGuard.Enabled;
        InitializePersonal();
        InitializeLearnset();
        InitializeGameText();
        InitializeMoves();
        InitializeEvos();
        InitializeGameInfo();
        // Uhuru detection (in InitializeGameInfo) can force passives off after the personal table was built with TM bits 104+ masked.
        if (passivesAtBuild != PassiveGuard.Enabled) InitializePersonal();
    }

    public void InitializePersonal()
    {
        GARCPersonal = GetGARCData("personal");
        // Uhuru's combined file has 93 junk entries + 36 trailing bytes; only FileCount-1 entries are real.
        byte[] combined = GARCPersonal.GetFile(GARCPersonal.FileCount - 1);
        int max = GARCPersonal.GetFile(0).Length * (GARCPersonal.FileCount - 1);
        Personal = new PersonalTable(combined.Length > max ? combined[..max] : combined, Version);
    }

    public void InitializeLearnset()
    {
        GARCLearnsets = GetGARCData("levelup");
        switch (Generation)
        {
            case 6:
                Learnsets = GARCLearnsets.Files.Select(file => new Learnset6(file)).ToArray();
                break;
            case 7:
                Learnsets = GARCLearnsets.Files.Select(file => new Learnset6(file)).ToArray();
                break;
        }
    }

    public void InitializeGameText()
    {
        GARCGameText = GetGARCData("gametext");
        GameTextStrings = GARCGameText.Files.Select(file => new TextFile(this, file, RemapCharacters).Lines).ToArray();
        FillMissingTextFromEnglish();
    }

    // A translation made for an older mod version can have fewer item/move names than the ROM has entries.
    // Fill the missing tail from the English text so the editors don't run off the end of the lists.
    private void FillMissingTextFromEnglish()
    {
        if (Generation != 7 || Language == 2) return;
        try
        {
            var gr = GetGARCReference("gametext");
            var english = gr == null ? null : LoadTextGarc(gr, 2);
            if (english?.Files == null) return;
            foreach (var name in new[] { TextName.ItemNames, TextName.MoveNames })
            {
                var tr = GetGameText(name);
                if (tr == null || tr.Index >= GameTextStrings.Length || tr.Index >= english.Files.Length) continue;
                string[] cur = GameTextStrings[tr.Index];
                string[] en = new TextFile(this, english.Files[tr.Index], RemapCharacters).Lines;
                if (en.Length <= cur.Length) continue;
                var merged = new string[en.Length];
                cur.CopyTo(merged, 0);
                for (int i = cur.Length; i < merged.Length; i++) merged[i] = en[i];
                GameTextStrings[tr.Index] = merged;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Could not fill missing text from English: {ex.Message}");
        }
    }

    public void InitializeMoves()
    {
        GARCMoves = GetGARCData("move");
        switch (Generation)
        {
            case 6:
                if (XY)
                    Moves = GARCMoves.Files.Select(file => new Move6(file)).ToArray();
                if (ORAS)
                    Moves = Mini.UnpackMini(GARCMoves.GetFile(0), "WD").Select(file => new Move6(file)).ToArray();
                break;
            case 7:
                Moves = Mini.UnpackMini(GARCMoves.GetFile(0), "WD").Select(file => new Move7(file)).ToArray();
                break;
        }
    }
    public void InitializeEvos()
    {
        var g = GetGARCData("evolution");
        byte[][] d = g.Files;
        switch (Generation)
        {
            case 6:
                Evolutions = d.Select(z => new EvolutionSet6(z)).ToArray();
                break;
            case 7:
                Evolutions = d.Select(z => new EvolutionSet7(z)).ToArray();
                break;
        }
    }

    private void InitializeGameInfo()
    {
        Info = new GameInfo(this);
        // Uhuru's trdata/trpoke hold 5/7 difficulty blocks per trainer name; stock ROMs stay at 0.
        if (Generation == 7)
            Info.TrainerBaseCount = TrainerBlocks.DetectBaseCount(GetText(TextName.TrainerNames).Length, GetGARCData("trdata")?.FileCount ?? 0, GetGARCData("trpoke")?.FileCount ?? 0);
        pk3DS.Core.Modding.UhuruGuard.Active = Info.TrainerBaseCount > 0; // reset on every open, so a stock ROM clears it
        PassiveGuard.EnforceOnOpen(); // after Uhuru detection: a toggle-only check is bypassed by enabling on one ROM and opening Uhuru next
    }

    public LazyGARCFile GetlzGARCData(string file)
    {
        var gr = GetGARCReference(file);
        if (gr == null) return null;
        gr = gr.LanguageVariant ? gr.GetRelativeGARC(TextLanguage, gr.Name) : gr;
        return new LazyGARCFile(GetlzGARC(file), gr, GetGARCPath(file));
    }

    public GARCFile GetGARCData(string file, bool skipRelative = false)
    {
        var gr = GetGARCReference(file);
        if (gr == null) return null;
        if (gr.LanguageVariant && !skipRelative)
            gr = gr.GetRelativeGARC(TextLanguage, gr.Name);
        return GetGARCByReference(gr);
    }

    public GARCFile GetGARCByReference(GARCReference gr)
    {
        try
        {
            return new(GetMemGARC(gr.Name), gr, GetGARCPath(gr.Name));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to load GARC {gr.Name}: {ex.Message}");
            return null;
        }
    }

    public string GetGARCPath(string file)
    {
        var gr = GetGARCReference(file);
        if (gr == null) return null;
        gr = gr.LanguageVariant ? gr.GetRelativeGARC(TextLanguage, gr.Name) : gr;
        string subloc = gr.Reference;
        return Path.Combine(RomFS, subloc);
    }

    private GARC.MemGARC GetMemGARC(string file)
    {
        return new(GetGARCPath(file));
    }

    private GARC.LazyGARC GetlzGARC(string file)
    {
        return new(GetGARCPath(file));
    }

    public string RomFS, ExeFS;

    // GetGARCByReference(reference) ignores the reference's own language offset: it re-resolves the archive by NAME
    // with the selected language, so asking it for the English text returned the selected language again. This
    // opens the requested language slot straight from its path.
    private GARCFile LoadTextGarc(GARCReference gr, int slot)
    {
        var rel = gr.GetRelativeGARC(slot, gr.Name);
        string path = Path.Combine(RomFS, rel.Reference);
        return new GARCFile(new GARC.MemGARC(path), rel, path);
    }

    public GARCReference GetGARCReference(string name) { return Files?.FirstOrDefault(f => f.Name == name); }
    public TextVariableCode GetVariableCode(string name) { return Variables?.FirstOrDefault(v => v.Name == name); }
    public TextVariableCode GetVariableName(int value) { return Variables?.FirstOrDefault(v => v.Code == value); }

    private TextReference GetGameText(TextName name) { return GameText?.FirstOrDefault(f => f.Name == name); }
    public TextData GetTextData(TextName file) => new(GetText(file));

    // While a randomizer runs, item / move / ability names are read in English whatever language is selected:
    // every name-based rule (curated shop lists, Mega Stones, Choice items, ability bans, move databases...) is
    // written in English, so in Spanish or Korean text none of them matched and e.g. no trainer got a held item.
    // Reads only: GetText always returns a copy.
    public bool LogicInEnglish;
    private readonly System.Collections.Generic.Dictionary<TextName, string[]> _englishLogic = [];
    private string _englishLogicFor;

    private string[] EnglishLogicText(TextName file, string[] current)
    {
        try
        {
            if (_englishLogicFor != RomFS) { _englishLogic.Clear(); _englishLogicFor = RomFS; }
            if (!_englishLogic.TryGetValue(file, out var en))
            {
                var gr = GetGARCReference("gametext");
                var english = gr == null ? null : LoadTextGarc(gr, 2);
                var tr = GetGameText(file);
                en = english?.Files != null && tr != null && tr.Index < english.Files.Length
                    ? new TextFile(this, english.Files[tr.Index], RemapCharacters).Lines : null;
                _englishLogic[file] = en;
            }
            if (en == null || en.Length == 0) return null;
            var merged = new string[Math.Max(en.Length, current.Length)];
            for (int i = 0; i < merged.Length; i++)
                merged[i] = i < en.Length && !string.IsNullOrEmpty(en[i]) ? en[i] : (i < current.Length ? current[i] : "");
            return merged;
        }
        catch { return null; }
    }

    public string[] GetText(TextName file)
    {
        if (LogicInEnglish && Generation == 7 && Language != 2 && (file is TextName.ItemNames or TextName.MoveNames or TextName.AbilityNames))
        {
            var curRef = GetGameText(file);
            if (curRef != null && GameTextStrings != null && curRef.Index < GameTextStrings.Length)
            {
                var en = EnglishLogicText(file, GameTextStrings[curRef.Index]);
                if (en != null) return en;
            }
        }
        var textRef = GetGameText(file);
        if (textRef == null || GameTextStrings == null || textRef.Index >= GameTextStrings.Length) return Array.Empty<string>();
        string[] raw = (string[])GameTextStrings[textRef.Index].Clone();

        if (file == TextName.SpeciesNames && Info != null && Info.MaxSpeciesID > 807)
        {
            int targetLen = Math.Max(raw.Length, Info.MaxSpeciesID + 1);
            if (raw.Length < targetLen)
            {
                Array.Resize(ref raw, targetLen);
            }
            for (int i = 808; i < raw.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(raw[i]))
                {
                    int gen8Index = i - 808;
                    if (gen8Index >= 0 && gen8Index < Gen89SpeciesNames.Names808_1025.Length)
                        raw[i] = Gen89SpeciesNames.Names808_1025[gen8Index];
                    else
                        raw[i] = $"Species {i}";
                }
            }
        }

        for (int i = 0; i < raw.Length; i++)
            raw[i] ??= "";

        return raw;
    }

    public bool SetText(TextName file, string[] strings)
    {
        GameTextStrings[GetGameText(file).Index] = strings;
        return true;
    }

    public void SaveText(TextName file)
    {
        int index = GetGameText(file).Index;
        GARCGameText.Files[index] = TextFile.GetBytes(this, GameTextStrings[index]);
        GARCGameText.Save();
    }

    public string GetGARCFileName(string requestedGARC)
    {
        // Hardcoded overrides for Gen 7 detection stability (verified for USUM/SM)
        if (Version == GameVersion.SN || Version == GameVersion.MN || Version == GameVersion.SM || Version == GameVersion.US || Version == GameVersion.UM || Version == GameVersion.USUM)
        {
            switch (requestedGARC)
            {
                case "menuicon": return USUM ? "a/0/6/2" : "a/0/9/3";
                case "itemicon": return USUM ? "a/0/6/1" : "a/0/9/4";
                case "owtrainer": return USUM ? "a/0/7/0" : "a/0/6/9";
                case "levelup": return USUM ? "a/0/1/3" : "a/0/1/2";
                case "move": return USUM ? "a/0/1/1" : "a/0/1/1";
            }
        }

        var garc = GetGARCReference(requestedGARC);
        if (garc == null)
            return "NULL_REFERENCE";
            
        if (garc.LanguageVariant)
            garc = garc.GetRelativeGARC(TextLanguage);

        return garc.Reference;
    }

    public int Language { get; set; }

    // Item names in English (language slot 2) whatever language is selected: the Mega Stone / Z-Crystal lists
    // are written in English, so looking them up in a Spanish or Korean item list finds nothing.
    private string[] _englishItems;
    public string[] EnglishItemNames
    {
        get
        {
            if (_englishItems != null) return _englishItems;
            try
            {
                if (Language == 2) return GetText(TextName.ItemNames);
                var gr = GetGARCReference("gametext");
                var english = gr == null ? null : LoadTextGarc(gr, 2);
                var tr = GetGameText(TextName.ItemNames);
                if (english?.Files != null && tr != null && tr.Index < english.Files.Length)
                    return _englishItems = new TextFile(this, english.Files[tr.Index], RemapCharacters).Lines;
            }
            catch { }
            return GetText(TextName.ItemNames);
        }
    }

    // Uhuru ships its Spanish text in the Korean language slot (the Spanish slot is just a copy of the
    // English one). Language slots in this tool: 2 = English, 6 = Spanish, 7 = Korean. When Spanish is selected and that is what the ROM looks like, read the Korean slot.
    private string _spanishCheckedFor;
    private bool _spanishIsKorean;

    /// <summary>
    /// Copies each move's description onto the given item (a TM's bag text), in every language of the ROM, so it is right
    /// whatever language the game is played in and whatever language is selected here. Returns how many languages changed.
    /// </summary>
    public int SyncItemTextFromMoves(System.Collections.Generic.IReadOnlyList<(int Item, int Move)> pairs)
    {
        var items = GetGameText(TextName.ItemFlavor);
        var moves = GetGameText(TextName.MoveFlavor);
        if (items == null || moves == null || pairs == null || pairs.Count == 0) return 0;

        bool Copy(string[] itemText, string[] moveText)
        {
            bool changed = false;
            foreach (var (item, move) in pairs)
            {
                if (item <= 0 || item >= itemText.Length || move <= 0 || move >= moveText.Length) continue;
                if (string.IsNullOrWhiteSpace(moveText[move]) || itemText[item] == moveText[move]) continue;
                itemText[item] = moveText[move];
                changed = true;
            }
            return changed;
        }

        int languages = 0;

        // The selected language goes through the text already in memory, so a later save does not undo it.
        string[] current = GetText(TextName.ItemFlavor);
        if (Copy(current, GetText(TextName.MoveFlavor)))
        {
            SetText(TextName.ItemFlavor, current);
            SaveText(TextName.ItemFlavor);
            languages++;
        }

        var gr = GetGARCReference("gametext");
        if (gr == null || !gr.LanguageVariant) return languages;
        for (int slot = 0; slot < 10; slot++)
        {
            if (slot == TextLanguage) continue;
            try
            {
                if (!File.Exists(Path.Combine(RomFS, gr.GetRelativeGARC(slot, gr.Name).Reference))) continue;
                var garc = LoadTextGarc(gr, slot);
                var files = garc.Files;
                if (items.Index >= files.Length || moves.Index >= files.Length) continue;
                string[] itemText = new TextFile(this, files[items.Index], RemapCharacters).Lines;
                if (!Copy(itemText, new TextFile(this, files[moves.Index], RemapCharacters).Lines)) continue;
                files[items.Index] = TextFile.GetBytes(this, itemText);
                garc.Files = files;
                garc.Save();
                languages++;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not update the TM descriptions of language {slot}: {ex.Message}");
            }
        }
        return languages;
    }

    public int TextLanguage
    {
        get
        {
            if (Language != 6 || Generation != 7 || string.IsNullOrEmpty(RomFS)) return Language;
            if (_spanishCheckedFor != RomFS)
            {
                _spanishCheckedFor = RomFS;
                _spanishIsKorean = false;
                try
                {
                    var gr = GetGARCReference("gametext");
                    if (gr != null && gr.LanguageVariant)
                    {
                        string P(int l) => Path.Combine(RomFS, gr.GetRelativeGARC(l, gr.Name).Reference);
                        string en = P(2), es = P(6), ko = P(7);
                        if (File.Exists(en) && File.Exists(es) && File.Exists(ko))
                        {
                            byte[] bEn = File.ReadAllBytes(en);
                            byte[] bEs = File.ReadAllBytes(es);
                            byte[] bKo = File.ReadAllBytes(ko);
                            _spanishIsKorean = bEn.AsSpan().SequenceEqual(bEs) && !bEn.AsSpan().SequenceEqual(bKo);
                        }
                    }
                }
                catch { _spanishIsKorean = false; }
            }
            return _spanishIsKorean ? 7 : 6;
        }
    }

    public GARCFile GARCPersonal, GARCLearnsets, GARCMoves, GARCGameText;
    public PersonalTable Personal { get; private set; }
    public Learnset[] Learnsets { get; private set; }
    public string[][] GameTextStrings { get; private set; }
    public Move[] Moves { get; private set; }
    public EvolutionSet[] Evolutions { get; private set; }

    public bool XY => Version == GameVersion.XY;
    public bool ORAS => Version is GameVersion.ORAS or GameVersion.ORASDEMO;
    public bool SM => Version is GameVersion.SM or GameVersion.SMDEMO or GameVersion.SN or GameVersion.MN;
    public bool USUM => Version is GameVersion.USUM or GameVersion.US or GameVersion.UM;
    
    public bool X => Version == GameVersion.X;
    public bool Y => Version == GameVersion.Y;
    public bool OR => Version == GameVersion.OR;
    public bool AS => Version == GameVersion.AS;
    public bool Sun => Version == GameVersion.SN || Files == GARCReference.GARCReference_SN;
    public bool Moon => Version == GameVersion.MN || Files == GARCReference.GARCReference_MN;
    public bool UltraSun => Version == GameVersion.US || (USUM && !UltraMoon);
    public bool UltraMoon => Version == GameVersion.UM ||
        Files == GARCReference.GARCReference_UM ||
        LooksLikeUltraMoonPath(RomFS);

    private static bool LooksLikeUltraMoonPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var segments = path.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg.Equals("UM", StringComparison.OrdinalIgnoreCase)) return true;
            if (seg.Contains("Ultra Moon", StringComparison.OrdinalIgnoreCase)) return true;
            if (seg.Contains("UltraMoon", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public int VersionID => (int)Version;

    public int MaxSpeciesID => (Info != null && Info.MaxSpeciesID > 0) ? Info.MaxSpeciesID : (XY || ORAS ? Legal.MaxSpeciesID_6 : SM ? Legal.MaxSpeciesID_7_SM : Legal.MaxSpeciesID_7_USUM);
    public int GARCVersion => XY || ORAS ? GARC.VER_4 : GARC.VER_6;

    public int Generation
    {
        get
        {
            if (XY || ORAS)
                return 6;
            if (SM || USUM)
                return 7;
            return -1;
        }
    }

    public bool IsRebuildable(int fileCount)
    {
        return fileCount switch
        {
            FILECOUNT_XY => Version == GameVersion.XY,
            FILECOUNT_ORAS => Version == GameVersion.ORAS,
            FILECOUNT_ORASDEMO => Version == GameVersion.ORASDEMO,
            FILECOUNT_SMDEMO => Version == GameVersion.SMDEMO,
            FILECOUNT_SM => Version is GameVersion.SM or GameVersion.SN or GameVersion.MN,
            FILECOUNT_USUM => Version is GameVersion.USUM or GameVersion.US or GameVersion.UM,
            _ => false,
        };
    }
}
