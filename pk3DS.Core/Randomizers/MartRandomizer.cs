using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using pk3DS.Core.CTR;

namespace pk3DS.Core.Randomizers;

public class MartRandomizer
{
    private readonly string RomFSPath;
    private readonly int Mode; // 1: Shuffle, 2: Random
    private readonly bool BanBadItems;
    private readonly bool RandomizeAllShops;

    private const int FlatRandomExpandedSlots = 20;

    private static readonly int[] BannedItems = [0x1B, 0x4B, 0x4C, 0x4D, 0x12, 0x121, 0x122, 0x123, 0x124];
    private static readonly byte[] Signature =
    [
        0x2D, 0x00, 0x00, 0x00, 0x3B, 0x00, 0x00, 0x00, 0x2F, 0x00, 0x00, 0x00, 0x3D, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF, 0xFF, 0x00, 0x00, 0x00, 0x00,
        0x10, 0x00, 0x00, 0x00, 0x0E, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00,
    ];
    private static readonly byte[] BPSignature =
    [
        0x09, 0x0B, 0x0D, 0x0F, 0x11, 0x13, 0x14, 0x15, 0x09, 0x04, 0x08, 0x0C, 0x05, 0x04, 0x0B, 0x03,
        0x0A, 0x06, 0x0A, 0x06, 0x04, 0x05, 0x07, 0x01,
    ];

    private static readonly int[] entries = [9, 11, 13, 15, 17, 19, 20, 21, 9, 4, 8, 12, 5, 4, 11, 3, 10, 6, 10, 6, 4, 5, 7, 1];
    private static readonly int[] entriesBP = [8, 7, 18, 12, 21, 16];

    private static readonly ushort[] MartTerminator = [78, 79];

    private const int TrialStages = 8;

    public static int[] ResolveEntryCounts(byte[] shopCro, int listStart, int listEnd, string croPath = null)
    {
        if (croPath != null && LoadCounts(croPath) is { } saved) return saved.Regular;

        var counts = (int[])entries.Clone();
        if (shopCro == null || listStart <= 0 || listEnd <= listStart || listEnd > shopCro.Length)
            return counts;

        var derived = new List<int>();
        int ofs = listStart, run = 0;
        ushort prev = 0;

        while (ofs + 1 < listEnd && derived.Count < TrialStages)
        {
            ushort v = BitConverter.ToUInt16(shopCro, ofs);
            ofs += 2; run++;
            if (run >= 2 && prev == MartTerminator[0] && v == MartTerminator[1])
            {
                derived.Add(run);
                run = 0;
            }
            prev = v;
        }

        // Only trust a complete reading. A partial one means this is not the layout expected, and
        // half-derived counts would be worse than the table.
        if (derived.Count != TrialStages) return counts;
        for (int i = 0; i < TrialStages; i++) counts[i] = derived[i];

        // Whatever the specialty shops' individual counts are, together they cannot exceed what is
        // left of the block.
        int remaining = ((listEnd - listStart) / 2) - derived.Sum();
        for (int i = TrialStages; i < counts.Length; i++)
        {
            if (remaining <= 0) { counts[i] = 0; continue; }
            counts[i] = Math.Min(counts[i], remaining);
            remaining -= counts[i];
        }
        return counts;
    }

    private static readonly string[] locations =
    [
        "No Trials", "1 Trial", "2 Trials", "3 Trials", "4 Trials", "5 Trials", "6 Trials", "7 Trials",
        "Konikoni City [Incenses]",
        "Konikoni City [Herbs]",
        "Hau'oli City [X Items]",
        "Route 2 [Misc]",
        "Heahea City [TMs]",
        "Royal Avenue [TMs]",
        "Route 8 [Misc]",
        "Paniola Town [Poké Balls]",
        "Malie City [TMs]",
        "Mount Hokulani [Vitamins]",
        "Seafolk Village [TMs]",
        "Konikoni City [TMs]",
        "Konikoni City [Stones]",
        "Thrifty Megamart, Left [Poké Balls]",
        "Thrifty Megamart, Middle [Misc]",
        "Thrifty Megamart, Right [Strange Souvenir]",
        "Route 5 [X Items]",
        "Konikoni City [X Items]",
        "Tapu Village [X Items]",
        "Mount Lanakila [X Items]",
    ];

    private static readonly string[] locationsBP =
    [
        "Battle Royale (Left) [Medicine]",
        "Battle Royale (Middle) [EV Training]",
        "Battle Royale (Right) [Held Items]",
        "Battle Tree (Left) [Trade Evolution Items]",
        "Battle Tree (Middle) [Held Items]",
        "Battle Tree (Right) [Mega Stones]",
        "Big Wave Beach [Misc]",
    ];

    // Guard Spec. (55), Dire Hit (56), X Attack (57), X Defense (58), X Speed (59), X Accuracy (60), X Sp. Atk (61), X Sp. Def (62).
    // (This list used to skip Dire Hit and end with id 355, which is not an X item.)
    private static readonly int[] XItemIDs = [55, 56, 57, 58, 59, 60, 61, 62];

    // Stones and trade/evolution items of the stock game (UPR-ZX's list). Ids from the 800s up differ between the
    // mods, so Ice Stone and the Expansion's own evolution items are found by name instead.
    private static readonly int[] VanillaEvolutionItemIDs =
    [
        80, 81, 82, 83, 84, 85, 107, 108, 109, 110, 221, 226, 227, 233, 235, 252,
        321, 322, 323, 324, 325, 326, 327, 537, 646, 647,
    ];

    // Ice Stone and the Expansion's own evolution items (Galarica Cuff/Wreath, apples, pots, sweets, scrolls, Black Augurite,
    // Peat Block, armors, Leader's Crest, teacups, Gimmighoul Coin). By id so it works in any language; only used when the
    // ROM is not Uhuru, whose ids in this range are something else.
    private static readonly int[] ExpansionEvolutionItemIDs = [849, .. Enumerable.Range(971, 24)];

    private static readonly string[] NamedEvolutionItems =
    [
        "Ice Stone", "Galarica Cuff", "Galarica Wreath", "Tart Apple", "Sweet Apple", "Cracked Pot", "Chipped Pot",
        "Strawberry Sweet", "Berry Sweet", "Love Sweet", "Star Sweet", "Clover Sweet", "Flower Sweet", "Ribbon Sweet",
        "Scroll of Darkness", "Scroll of Waters", "Black Augurite", "Peat Block", "Auspicious Armor", "Malicious Armor",
        "Leader's Crest", "Syrupy Apple", "Unremarkable Teacup", "Masterpiece Teacup", "Gimmighoul Coin",
    ];

    // "Guarantee Evolution Items" / "Guarantee X Items": every one of them is sold in some shop after the randomization.
    public bool GuaranteeEvolutionItems;
    public bool GuaranteeXItems;

    // Item names of the ROM, used to find the guaranteed items that are matched by name.
    public string[] ItemNames;

    // Set when a guaranteed item had no shop slot left; the caller reports it.
    public static string GuaranteeNote { get; private set; }

    private int[] BuildGuaranteed()
    {
        var ids = new List<int>();
        bool Valid(int id) => id > 0 && (ItemNames == null || id < ItemNames.Length)
                              && !(pk3DS.Core.Modding.UhuruGuard.Active && IsUhuruJunkId(id) && !IsUhuruWanted(id));

        if (GuaranteeEvolutionItems)
        {
            ids.AddRange(VanillaEvolutionItemIDs.Where(Valid));
            if (!pk3DS.Core.Modding.UhuruGuard.Active)
                ids.AddRange(ExpansionEvolutionItemIDs.Where(Valid));
            if (ItemNames != null)
            {
                foreach (string wanted in NamedEvolutionItems)
                {
                    string key = NormalizeItemName(wanted);
                    int idx = Array.FindIndex(ItemNames, n => NormalizeItemName(n) == key);
                    if (idx > 0 && Valid(idx)) ids.Add(idx);
                }
            }
        }

        if (GuaranteeXItems)
            ids.AddRange(XItemIDs.Where(Valid));

        return [.. ids.Distinct()];
    }

    // Competitive restock: any guaranteed item that no shop ended up with is added to a shop that takes general stock.
    private void PlaceMissing(int[][] regular, int[] guaranteed)
    {
        GuaranteeNote = null;
        if (guaranteed.Length == 0) return;

        var present = new HashSet<int>(regular.Where(r => r != null).SelectMany(r => r));
        var missing = guaranteed.Where(g => !present.Contains(g)).ToList();
        if (missing.Count == 0) return;

        var eligible = new List<int>();
        for (int i = TrialStages; i < regular.Length; i++)
        {
            string where = i < locations.Length ? locations[i] : "";
            if (regular[i] == null || where.Contains("[X Items]") || where.Contains("[TMs]")) continue;
            eligible.Add(i);
        }

        int unplaced = 0;
        int turn = eligible.Count > 0 ? (int)(Util.Random32() % (uint)eligible.Count) : 0;
        foreach (int item in missing)
        {
            bool placed = false;
            for (int attempt = 0; attempt < eligible.Count && !placed; attempt++)
            {
                int shop = eligible[(turn + attempt) % eligible.Count];
                var list = regular[shop];
                if (ExpandSlots && list.Length < MaxExpandedSlots)
                {
                    Array.Resize(ref regular[shop], list.Length + 1);
                    regular[shop][^1] = item;
                    placed = true;
                }
                else
                {
                    // No room to grow: take over a slot that is not itself a guaranteed item.
                    var slots = Enumerable.Range(0, list.Length).Where(k => Array.IndexOf(guaranteed, list[k]) < 0).ToList();
                    if (slots.Count == 0) continue;
                    list[slots[(int)(Util.Random32() % (uint)slots.Count)]] = item;
                    placed = true;
                }
            }
            turn++;
            if (!placed) unplaced++;
        }

        if (unplaced > 0)
            GuaranteeNote = unplaced + " guaranteed item(s) could not be placed: no shop had room for them.";
    }

    private const int MaxExpandedSlots = 128;

    public static string ExpansionSkipped { get; private set; }

    public static bool ExpandSlots { get; set; } = true;

    private static string CountsPath(string croPath) =>
        Path.Combine(Path.GetDirectoryName(croPath) ?? "", "Shop.slotcounts.txt");

    public static void SaveCounts(string croPath, int[] regular, int[] bp)
    {
        try
        {
            long size = new FileInfo(croPath).Length;
            File.WriteAllText(CountsPath(croPath),
                size + Environment.NewLine +
                string.Join(",", regular) + Environment.NewLine +
                string.Join(",", bp));
        }
        catch { /* the ROM is already correct; losing the note only affects display */ }
    }

    public static (int[] Regular, int[] BP)? LoadCounts(string croPath)
    {
        try
        {
            string p = CountsPath(croPath);
            if (!File.Exists(p) || !File.Exists(croPath)) return null;
            var lines = File.ReadAllLines(p);
            if (lines.Length < 3) return null;

            // Only trust the note if it describes the file that is actually there.
            if (!long.TryParse(lines[0].Trim(), out long size) || size != new FileInfo(croPath).Length)
                return null;

            int[] Parse(string s) => [.. s.Split(',', StringSplitOptions.RemoveEmptyEntries)
                                          .Select(x => int.TryParse(x.Trim(), out int v) ? v : 0)];
            var reg = Parse(lines[1]);
            var bp = Parse(lines[2]);
            if (reg.Length != entries.Length || bp.Length != entriesBP.Length) return null;
            if (reg.Any(v => v <= 0) || bp.Any(v => v <= 0)) return null;
            return (reg, bp);
        }
        catch { return null; }
    }

    public MartRandomizer(string romfsPath, int mode, bool banBadItems, bool randomizeAllShops = false)
    {
        RomFSPath = romfsPath;
        Mode = mode;
        BanBadItems = banBadItems;
        RandomizeAllShops = randomizeAllShops;
    }

    private ZCrystalFilter ZFilter = new(null);

    // Every usable item id of the ROM (vanilla and mod-added: new Mega Stones, evolution items...).
    // Built by the caller from the real item table; when it is null the old 1..max roll is used.
    public int[] ItemPool;

    // The regular Poke Mart (entries 0-7, the trial-stage mart) is left exactly as it is. Set by the universal
    // randomizer unless Competitive mode asked for the competitive mart stock.
    public bool LeaveMainMart;

    // Uhuru item ids that should never be handed out by a shop randomizer: key items, story / quest items, HMs,
    // data cards, sell-only treasures, Z-Crystals and the Uhuru-only mechanic items (Dynamax Band, Tera Orb...).
    // Ids come from Uhuru's own item table (ids >= 700 are Uhuru/Expanded additions); star-marked (★) items
    // are Uhuru's own special items and are excluded by name in IsJunkName.
    private static readonly (int From, int To)[] UhuruJunkRanges =
    [
        (86, 93), (106, 106), (115, 119), (137, 148),               // treasures, Rare Bone, ROMs, mail cards
        (420, 491), (501, 504),                                      // HMs and the whole key item block
        (521, 536),                                                  // data cards, Green Orb, Lock Capsule, Red/Blue Orb...
        (578, 591),                                                  // Prop Case, Dragon Skull, Big Nugget, relics
        (616, 617), (621, 638), (641, 643), (651, 655),              // light/dark stones, passes, DNA, Reveal Glass, Poke Flute, fertilizers
        (689, 689), (695, 703), (704, 709), (712, 751),              // Lotad/Wailmer pails, passes, Devon / Magma / Aqua key items
        (771, 775),                                                  // meteorites, Eon Flute
        (776, 836), (921, 933), (947, 947),                          // every Z-Crystal, Z-Ring and Silver/Gold badges
        (837, 844), (847, 848), (850, 850), (857, 858), (860, 860),  // outfits, Zygarde Cube, Tera Orb, Poke Flutes
        (896, 896), (934, 946), (948, 959), (962, 965), (971, 972), (984, 985), // Dynamax Band, petals, coupons, Tera Crystal, swords, scrolls
    ];

    // The only Uhuru-added items the randomizers are meant to hand out: every Tera Shard, Loaded Dice, Covert Cloak,
    // Fairy Feather, Clear Amulet, Heavy-Duty Boots, Booster Energy, Mirror Herb, Legend Plate, Throat Spray,
    // Eject Pack and Punching Glove. (Ids 859 and 861-878 are the shards; 885-895 are the other held items.)
    public static bool IsUhuruWanted(int id) => id == 859 || (id >= 861 && id <= 878) || (id >= 885 && id <= 895);

    public static bool IsJunkName(string name)
    {
        string n = (name ?? "").Trim();
        if (n.Length == 0 || n is "???" or "-----" or "(?)") return true;
        if (n[0] == '★') return true;
        if (ZCrystalFilter.IsZCrystalName(n)) return true;
        // Spanish/other languages: "Normastal Z", "Cristal Z (Liam)" etc.
        if ((n.EndsWith(" Z", StringComparison.OrdinalIgnoreCase) && n.Contains("stal", StringComparison.OrdinalIgnoreCase))
            || n.StartsWith("Cristal Z", StringComparison.OrdinalIgnoreCase)) return true;
        // Mod-added mechanic / quest items whose ids differ between the mods, so they are matched by name (English and Spanish).
        string key = NormalizeItemName(n);
        foreach (string bad in NonShopNameParts)
            if (key.Contains(bad)) return true;
        return false;
    }

    private static readonly string[] NonShopNameParts =
    [
        "zring", "zpowerring", "pulseraz", "petal", "petalo", "coupon", "cupon", "dynamaxband", "bandadinamax", "teraorb", "orbeteracristal",
        "zygardecube", "cubozygarde", "pokeflute", "pokeflauta", "pokeballajena", "strangeball", "foreignball",
        // Key items of the earlier games that the Expansion carries (unused in this one), English and Spanish.
        "portalentillas", "lenscase", "kitmaquillaje", "makeupkit", "holomisor", "holocaster", "reglamento", "rulebook",
        "megabroche", "megacharm", "megabrazalete", "megabracelet", "megaring", "megaanillo", "megaguante", "megaglove",
        "llavesecreta", "secretkey", "trajemagma", "magmasuit", "trajeaqua", "aquasuit",
    ];

    public static bool IsUhuruJunkId(int id)
    {
        foreach (var (from, to) in UhuruJunkRanges)
            if (id >= from && id <= to) return true;
        return false;
    }

    // Item names (letters and digits only, lower-case, accents dropped) as a name-keyed set; the shop randomizer matches on names
    // because the ids differ between the stock game and the mods.
    public static string NormalizeItemName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var sb = new System.Text.StringBuilder();
        foreach (char c in name.Normalize(System.Text.NormalizationForm.FormD))
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    // What the regular Poke Marts sell (UPR-ZX's "regular shop items").
    private static readonly HashSet<string> RegularShopItemNames = new(
        new[]
        {
            "Poké Ball", "Great Ball", "Ultra Ball", "Potion", "Super Potion", "Hyper Potion", "Max Potion", "Full Restore", "Revive",
            "Antidote", "Parlyz Heal", "Awakening", "Burn Heal", "Ice Heal", "Full Heal", "Escape Rope", "Repel", "Super Repel",
            "Max Repel", "Honey", "Adrenaline Orb",
        }.Select(NormalizeItemName));

    // Money items and other things that break the economy or the pacing when a shop sells them (UPR-ZX's "overpowered shop items").
    private static readonly HashSet<string> OverpoweredShopItemNames = new(
        new[]
        {
            "Lava Cookie", "Berry Juice", "Rare Candy", "Old Gateau", "Tiny Mushroom", "Big Mushroom", "Pearl", "Big Pearl", "Stardust",
            "Star Piece", "Nugget", "Rare Bone", "Lansat Berry", "Starf Berry", "Enigma Berry", "Micle Berry", "Custap Berry",
            "Jaboca Berry", "Rowap Berry", "Lucky Egg", "Pretty Feather", "Balm Mushroom", "Big Nugget", "Pearl String", "Comet Shard",
            "Relic Copper", "Relic Silver", "Relic Gold", "Relic Vase", "Relic Band", "Relic Statue", "Relic Crown", "Casteliacone",
        }.Select(NormalizeItemName));

    private static readonly System.Text.RegularExpressions.Regex BattleStatItemName = new(
        @"^\s*(X\s?(Attack|Defen[sc]e|Sp\.?\s?(Atk|Def)|Speed|Accuracy|Special)|Dire Hit|Guard Spec\.?)(\s?\d)?\s*$"
        + @"|^\s*(Ataque|Defensa|Velocidad|Precisi[oó]n|Ataq\.\s?Esp\.|Def\.\s?Esp\.|Especial|Cr[ií]tico|Directo|Guardia|Protecci[oó]n)\s+X(\s?\d)?\s*$"
        + @"|\sX\s?[236]\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // X Attack, X Defense, Dire Hit, Guard Spec. ... in any language, including the Expansion's x2 / x3 / x6 versions.
    public static bool IsBattleStatItem(int id, string name) =>
        (id >= 55 && id <= 62) || (!string.IsNullOrEmpty(name) && BattleStatItemName.IsMatch(name));

    // Ids the game itself files in the Key Items pocket (bit 1 of the pocket byte, the high byte of the u16 at offset 8 of each
    // 36-byte Gen 7 item record). Read from the ROM's item table, so it also covers every key/unused item the Expansion adds.
    private static HashSet<int> _keyPocketIds = [];

    public static void LoadKeyPocket(GameConfig config)
    {
        try
        {
            var set = new HashSet<int>();
            if (config != null && config.Generation == 7)
            {
                var files = config.GetGARCData("item")?.Files;
                if (files != null)
                    for (int i = 0; i < files.Length; i++)
                        if (files[i] != null && files[i].Length >= 10 && (files[i][9] & 2) != 0) set.Add(i);
            }
            _keyPocketIds = set;
        }
        catch { _keyPocketIds = []; }
    }

    public static bool IsKeyPocketItem(int id) => _keyPocketIds.Contains(id);

    // "Ban bad items": besides the fixed ids, everything that is useless as a reward is dropped by name (any language):
    // Data Cards, nectars, Shoal Salt / Shell, mulch, and mail.
    private static readonly string[] BadItemNameParts =
    [
        "tarjetadatos", "datacard", "nectar", "salcardumen", "shoalsalt", "conchacardumen", "shoalshell",
        "abono", "mulch", "carta", "mail",
    ];

    public static bool IsBadItemName(string name)
    {
        string n = NormalizeItemName(name);
        if (n.Length == 0) return false;
        foreach (var part in BadItemNameParts)
            if (n.Contains(part)) return true;
        return false;
    }

    public static int[] BuildItemPool(GameConfig config, int maxItemID, bool banBadItems, bool banRegularItems = false, bool banOverpoweredItems = false)
    {
        try
        {
            string[] names = config.GetText(TextName.ItemNames);
            if (names == null || names.Length == 0) return null;
            int max = Math.Max(maxItemID, names.Length - 1);
            int garc = config.GetGARCData("item")?.Files.Length ?? 0;
            if (garc > 0) max = Math.Min(max, garc - 1);
            LoadKeyPocket(config);
            var keys = new HashSet<ushort>(Legal.Pouch_Key_SM);
            var zs = new HashSet<ushort>(Legal.Pouch_ZCrystal_SM.Concat(Legal.Pouch_ZCrystal_USUM));
            var pool = new List<int>();
            for (int i = 1; i <= max && i < names.Length; i++)
            {
                string nm = names[i]?.Trim();
                if (string.IsNullOrEmpty(nm) || nm is "???" or "-----" or "(?)") continue; // "(?)" = unused item slot
                if (System.Text.RegularExpressions.Regex.IsMatch(nm, @"^Item \d+$")) continue; // padding placeholder
                if (keys.Contains((ushort)i) || zs.Contains((ushort)i) || ZCrystalFilter.IsZCrystalName(nm)) continue;
                if (pk3DS.Core.Modding.UhuruGuard.Active && !IsUhuruWanted(i) && (IsUhuruJunkId(i) || IsJunkName(nm))) continue;
                if (IsKeyPocketItem(i) && !(pk3DS.Core.Modding.UhuruGuard.Active && IsUhuruWanted(i))) continue; // anything the game files as a key item
                if (IsBattleStatItem(i, nm)) continue; // X items (and their x2/x3/x6 versions) are rarely used, so they are not handed out at random
                if (IsJunkName(nm) && !(pk3DS.Core.Modding.UhuruGuard.Active && IsUhuruWanted(i))) continue; // Z-Ring, petals, coupons, Z-Crystals... on any ROM
                if (banBadItems && Array.IndexOf(BannedItems, i) >= 0) continue;
                if (banBadItems && IsBadItemName(nm) && !(pk3DS.Core.Modding.UhuruGuard.Active && IsUhuruWanted(i))) continue;
                if (banRegularItems && RegularShopItemNames.Contains(NormalizeItemName(nm))) continue;
                if (banOverpoweredItems && OverpoweredShopItemNames.Contains(NormalizeItemName(nm))) continue;
                pool.Add(i);
            }
            return pool.Count > 0 ? [.. pool] : null;
        }
        catch { return null; }
    }

    // Item ids of the stock game's non-shop items (treasures, HMs, key items, data cards, relics, Z-Crystals...). Ids in this
    // range are the same in the Expansion, so they are removed from the shop pool of every ROM, not only Uhuru.
    private static readonly (int From, int To)[] NonShopRanges =
    [
        (86, 93), (106, 106), (115, 119), (137, 148), (420, 491), (501, 504), (521, 536), (578, 591),
        (616, 617), (621, 638), (641, 643), (651, 655), (689, 689), (695, 709), (712, 751), (771, 836),
    ];

    private static readonly System.Text.RegularExpressions.Regex TMHMName =
        new(@"^\s*(TM|HM|MT|MO|CT)\s?\d+", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static bool IsTMOrHM(int id, string name) =>
        (id >= 328 && id <= 427) || Legal.Pouch_TMHM_SM.Contains((ushort)id) || (name != null && TMHMName.IsMatch(name));

    // True for items that must not sit in an ordinary shop (key items, treasures, Z-Ring, petals, coupons...). TMs are handled by their own shops.
    private static bool IsNonShopItem(int id, string name)
    {
        if (id <= 0) return false;
        if (pk3DS.Core.Modding.UhuruGuard.Active && IsUhuruWanted(id)) return false;
        if (IsJunkName(name) || Legal.Pouch_Key_SM.Contains((ushort)id) || IsKeyPocketItem(id)) return true;
        foreach (var (from, to) in NonShopRanges)
            if (id >= from && id <= to) return true;
        return false;
    }

    // Takes TMs/HMs (they only belong in the TM shops), key items, unused key items and junk (treasures, data cards, relics,
    // Z-Crystals, placeholders) out of a shop pool. Uhuru's own wanted extras are kept. Returns the pool unchanged if nothing is left.
    public static int[] FilterShopPool(int[] pool, GameConfig config)
    {
        if (pool == null) return null;
        string[] names = config.GetText(TextName.ItemNames);
        LoadKeyPocket(config);
        var keys = new HashSet<ushort>(Legal.Pouch_Key_SM);
        var kept = pool.Where(i =>
        {
            if (pk3DS.Core.Modding.UhuruGuard.Active && IsUhuruWanted(i)) return true;
            string nm = names != null && i < names.Length ? names[i] : null;
            if (IsTMOrHM(i, nm) || keys.Contains((ushort)i) || IsKeyPocketItem(i) || IsJunkName(nm)) return false;
            foreach (var (from, to) in NonShopRanges)
                if (i >= from && i <= to) return false;
            return true;
        }).ToArray();
        return kept.Length > 0 ? kept : pool;
    }

    // Item ids a shop randomizer may hand out, from the real item table (vanilla + Expanded + Uhuru), minus the
    // ids in `exclude`. Used by the CRO "Poke Mart" editor so it is not limited to the vanilla item list.
    public static int[] BuildEditorPool(GameConfig config, ICollection<int> exclude)
    {
        int[] pool = BuildItemPool(config, config.Info.MaxItemID, false);
        if (pool == null) return null;
        string[] names = config.GetText(TextName.ItemNames);
        var kept = pool.Where(i => (exclude == null || !exclude.Contains(i))
                                   && (IsUhuruWanted(i) || (!IsUhuruJunkId(i)
                                       && !(names != null && i < names.Length && IsJunkName(names[i]))))).ToArray();
        return kept.Length > 0 ? FilterShopPool(kept, config) : null;
    }

    private int RandomItemId(int maxItemID)
    {
        if (ItemPool != null && ItemPool.Length > 0)
            return ItemPool[(int)(Util.Random32() % (uint)ItemPool.Length)];
        int item;
        int guard = 0;
        do
        {
            item = (int)(Util.Random32() % (uint)(maxItemID > 0 ? maxItemID : 800)) + 1;
        } while (guard++ < 256 &&
                 ((BanBadItems && Array.IndexOf(BannedItems, item) >= 0) || ZFilter.IsZCrystal(item)));
        return item;
    }

    public void Execute(int maxItemID)
    {
        if (Mode == 0) return;
        string croPath = Path.Combine(RomFSPath, "Shop.cro");
        if (!File.Exists(croPath)) return;
        if (pk3DS.Core.Modding.UhuruGuard.RefusalFor(croPath) != null) return; // Uhuru: Shop.cro is not patched unchecked

        byte[] data = File.ReadAllBytes(croPath);
        uint segmentTableOffset = BitConverter.ToUInt32(data, 0xC8);
        int rodataOffset = (int)BitConverter.ToUInt32(data, (int)segmentTableOffset + 0x0C);
        int offset = Util.IndexOfBytes(data, Signature, rodataOffset, 0) + Signature.Length;
        if (offset < Signature.Length) return;

        // Guaranteed items go first, the rest of the slots are random, and the whole stock is shuffled across the shops.
        int[] guaranteed = BuildGuaranteed();
        GuaranteeNote = null;
        Queue<int> stock = null;
        if (guaranteed.Length > 0)
        {
            int total = 0;
            for (int entry = TrialStages; entry < entries.Length; entry++) total += entries[entry];

            var items = new List<int>(guaranteed.Take(total));
            if (guaranteed.Length > total)
                GuaranteeNote = (guaranteed.Length - total) + " guaranteed item(s) could not be placed: the shops have only " + total + " slots.";

            var used = new HashSet<int>(items);
            while (items.Count < total)
            {
                int item = RandomItemId(maxItemID);
                for (int tries = 0; tries < 50 && used.Contains(item); tries++)
                    item = RandomItemId(maxItemID);
                used.Add(item);
                items.Add(item);
            }

            var arr = items.ToArray();
            Util.Shuffle(arr);
            stock = new Queue<int>(arr);
        }

        int currentOfs = offset;
        for (int entry = 0; entry < entries.Length; entry++)
        {
            int count = entries[entry];
            if (entry < TrialStages) { currentOfs += 2 * count; continue; } // the regular mart (Uhuru's own, or the stock one) is not a special shop
            for (int i = 0; i < count; i++)
            {
                int item = stock != null && stock.Count > 0 ? stock.Dequeue() : RandomItemId(maxItemID);
                Array.Copy(BitConverter.GetBytes((ushort)item), 0, data, currentOfs + (2 * i), 2);
            }
            currentOfs += 2 * count;
        }

        CROUtil.UpdateHashes(data);
        File.WriteAllBytes(croPath, data);
    }

    /// <summary>Why the last <see cref="ExecuteInPlace"/> changed nothing (null when it worked).</summary>
    public static string InPlaceNote { get; private set; }

    /// <summary>
    /// Special Shops for any ROM (Expansion included): shop positions are read from the CRO's own
    /// relocation table instead of searching for the vanilla byte signature, which an edited
    /// Shop.cro no longer contains. Slot counts never change. TM shops are left exactly as they are.
    /// </summary>
    public bool ExecuteInPlace(int maxItemID)
    {
        InPlaceNote = null;
        string croPath = Path.Combine(RomFSPath, "Shop.cro");
        if (Mode == 0) return false;
        if (!File.Exists(croPath)) { InPlaceNote = "Shop.cro was not found."; return false; }

        byte[] data = File.ReadAllBytes(croPath);
        var layout = MartLayout.Read(data);
        if (!layout.Valid) { InPlaceNote = "the shop table of Shop.cro could not be read"; return false; }
        var problems = layout.Validate(data);
        if (problems.Count > 0) { InPlaceNote = "Shop.cro did not validate (" + problems[0] + ")"; return false; }

        var regular = new int[layout.ShopOffsets.Length][];
        var slots = new List<(int Shop, int Slot)>();
        var tmShops = new List<int>();
        for (int i = 0; i < regular.Length; i++)
        {
            string where = i < locations.Length ? locations[i] : "";
            if (i < TrialStages) continue;                    // the regular mart is not a special shop
            if (where.Contains("[TMs]"))                       // TM shops only ever hold TMs, restocked among themselves
            {
                int n = layout.ShopCounts[i];
                var tl = new int[n];
                for (int k = 0; k < n; k++) tl[k] = BitConverter.ToUInt16(data, layout.ShopOffsets[i] + (2 * k));
                regular[i] = tl;
                tmShops.Add(i);
                continue;
            }
            int have = layout.ShopCounts[i];
            var list = new int[have];
            for (int k = 0; k < have; k++)
            {
                list[k] = BitConverter.ToUInt16(data, layout.ShopOffsets[i] + (2 * k));
                slots.Add((i, k));
            }
            regular[i] = list;
        }
        if (slots.Count == 0) { InPlaceNote = "no special shop was found"; return false; }

        int[] guaranteed = BuildGuaranteed();
        GuaranteeNote = null;
        var fresh = new int[slots.Count];
        if (Mode == 1)
        {
            // Shuffle: the same items, moved around between the shops.
            for (int n = 0; n < fresh.Length; n++)
            {
                int old = regular[slots[n].Shop][slots[n].Slot];
                string oldName = ItemNames != null && old < ItemNames.Length ? ItemNames[old] : null;
                // A shop left with junk by an earlier run (Z-Ring, key items...) gets a proper item instead of passing it on.
                fresh[n] = IsNonShopItem(old, oldName) ? RandomItemId(maxItemID) : old;
            }
            Util.Shuffle(fresh);
        }
        else
        {
            for (int n = 0; n < fresh.Length; n++) fresh[n] = RandomItemId(maxItemID);
        }

        if (guaranteed.Length > 0)
        {
            var wanted = guaranteed.Take(fresh.Length).ToList();
            if (guaranteed.Length > fresh.Length)
                GuaranteeNote = (guaranteed.Length - fresh.Length) + " guaranteed item(s) could not be placed: the shops have only " + fresh.Length + " slots.";
            var order = Enumerable.Range(0, fresh.Length).ToArray();
            Util.Shuffle(order);
            int put = 0;
            foreach (int g in wanted)
            {
                if (Array.IndexOf(fresh, g) >= 0) continue;
                fresh[order[put++ % order.Length]] = g;
            }
        }

        for (int n = 0; n < slots.Count; n++) regular[slots[n].Shop][slots[n].Slot] = fresh[n];

        // TM shops: Shuffle moves their TMs around between them, Random draws other TMs. Only TMs go in, and each TM is used once.
        if (tmShops.Count > 0)
        {
            var tmSlots = tmShops.SelectMany(sh => Enumerable.Range(0, regular[sh].Length).Select(k => (sh, k))).ToList();
            var tmIds = new List<int>();
            if (Mode == 1) tmIds.AddRange(tmSlots.Select(t => regular[t.sh][t.k]));
            else if (ItemNames != null)
                for (int id = 1; id < ItemNames.Length; id++)
                    if (ItemNames[id] != null && TMHMName.IsMatch(ItemNames[id]) && !ItemNames[id].StartsWith("HM", StringComparison.OrdinalIgnoreCase)
                        && !ItemNames[id].StartsWith("MO", StringComparison.OrdinalIgnoreCase)) tmIds.Add(id);
            var arr = tmIds.ToArray();
            Util.Shuffle(arr);
            if (arr.Length >= tmSlots.Count)
                for (int n = 0; n < tmSlots.Count; n++) regular[tmSlots[n].sh][tmSlots[n].k] = arr[n];
        }

        var bp = new int[layout.BPOffsets.Length][];
        data = MartLayout.Rebuild(data, regular, bp, out _);

        var after = MartLayout.Read(data);
        var afterProblems = after.Validate(data);
        if (!after.Valid || afterProblems.Count > 0)
        {
            InPlaceNote = "the rewritten Shop.cro did not validate, so it was NOT saved";
            return false;
        }

        CROUtil.UpdateHashes(data);
        File.WriteAllBytes(croPath, data);
        return true;
    }

    public (int[] Regular, int[] BP) ExecuteCompetitive(int maxItemID, GameConfig config)
    {
        string croPath = Path.Combine(RomFSPath, "Shop.cro");
        if (!File.Exists(croPath)) return (null, null);
        if (pk3DS.Core.Modding.UhuruGuard.RefusalFor(croPath) is { } uhuru)
        {
            ExpansionSkipped = uhuru + " The shops are unchanged.";
            return (null, null);
        }

        byte[] data = File.ReadAllBytes(croPath);
        var layout = MartLayout.Read(data);
        if (!layout.Valid)
        {
            ExpansionSkipped = "Shop.cro's shop table could not be read, so no shop was changed.";
            return (null, null);
        }

        var problems = layout.Validate(data);
        if (problems.Count > 0)
        {
            ExpansionSkipped = "Shop.cro did not validate (" + problems[0] + "), so no shop was changed.";
            return (null, null);
        }

        string[] itemNames = config != null ? config.GetText(TextName.ItemNames) : [];
        ZFilter = new ZCrystalFilter(itemNames);

        string[] Present(string[] cat)
        {
            if (cat == null || cat.Length == 0) return cat ?? [];
            var kept = new List<string>(cat.Length);
            foreach (string n in cat)
            {
                if (ZCrystalFilter.IsZCrystalName(n)) continue;
                if (Array.FindIndex(itemNames, z => Competitive.GameNameComparer.Instance.Equals(z, n)) > 0)
                    kept.Add(n);
            }
            return [.. kept];
        }

        int GetItemByName(string name)
        {
            // A curated list should never name a crystal, but this is the single door every shop
            // item comes through, so it is checked here rather than trusted upstream.
            if (ZCrystalFilter.IsZCrystalName(name)) return 1;
            if (itemNames.Length == 0 || string.IsNullOrEmpty(name)) return 1;
            int idx = Array.FindIndex(itemNames, z => Competitive.GameNameComparer.Instance.Equals(z, name));
            return idx > 0 ? idx : 1;
        }

        string[] mainShopItems = Competitive.CompetitiveDatabase.MainShopItems;
        string[] tmPool = BuildTMPool(itemNames);
        string[] mintPool = BuildMintPool(itemNames);
        int tmCursor = 0;

        var regular = new int[layout.ShopOffsets.Length][];
        for (int i = 0; i < regular.Length; i++)
        {
            string where = i < locations.Length ? locations[i] : "";
            bool flat = false;
            var cat = LeaveMainMart && i < TrialStages
                ? null   // regular mart: left exactly as it was
                : Present(ResolveRegularCategory(i, mainShopItems, tmPool, mintPool, RandomizeAllShops, out flat));
            int have = layout.ShopCounts[i];

            // Each TM shop draws its own slice of the shuffled pool, so two of them never stock
            // the same TMs.
            if (cat != null && where.Contains("[TMs]") && tmPool.Length > 0)
            {
                int want = ExpandSlots ? Math.Min(Math.Max(have, tmPool.Length / 4), MaxExpandedSlots) : have;
                var slice = new List<string>();
                for (int k = 0; k < want; k++) slice.Add(tmPool[tmCursor++ % tmPool.Length]);
                cat = [.. slice];
            }

            if (cat == null) { regular[i] = null; continue; }   // left exactly as it was

            int size = have;
            if (ExpandSlots && !(pk3DS.Core.Modding.UhuruGuard.Active && i <= 7)) // Uhuru's trial-stage marts keep their slot count
            {
                int wanted = flat ? FlatRandomExpandedSlots : cat.Length;
                if (wanted > 0) size = Math.Min(Math.Max(have, wanted), MaxExpandedSlots);
            }

            var list = new int[size];
            for (int k = 0; k < size; k++)
            {
                list[k] = where.Contains("[X Items]")
                    ? XItemIDs[k % XItemIDs.Length]
                    : flat || cat.Length == 0
                        ? RandomItemId(maxItemID)
                        : GetItemByName(cat[k % cat.Length]);
            }
            regular[i] = list;
        }

        PlaceMissing(regular, BuildGuaranteed());

        var bp = new int[layout.BPOffsets.Length][];
        for (int i = 0; i < bp.Length; i++)
        {
            var cat = Present(ResolveBPCategory(i, RandomizeAllShops, out bool flat));
            if (cat == null) { bp[i] = null; continue; }

            int have = layout.BPCounts[i];
            int size = have;
            if (ExpandSlots)
            {
                int wanted = flat ? FlatRandomExpandedSlots : cat.Length;
                if (wanted > 0) size = Math.Min(Math.Max(have, wanted), MaxExpandedSlots);
            }

            var list = new int[size];
            for (int k = 0; k < size; k++)
                list[k] = flat || cat.Length == 0 ? RandomItemId(maxItemID) : GetItemByName(cat[k % cat.Length]);
            bp[i] = list;
        }

        data = MartLayout.Rebuild(data, regular, bp, out var log);

        // Never save a Shop.cro whose own shop table no longer reads back. This is the check that
        // would have caught the previous model on its first run instead of in game.
        var after = MartLayout.Read(data);
        var afterProblems = after.Validate(data);
        if (!after.Valid || afterProblems.Count > 0)
        {
            ExpansionSkipped = "The rewritten Shop.cro did not validate (" +
                               (afterProblems.Count > 0 ? afterProblems[0] : "layout unreadable") +
                               "), so it was NOT saved and the shops are unchanged.";
            return (null, null);
        }

        CROUtil.UpdateHashes(data);
        File.WriteAllBytes(croPath, data);

        ExpansionSkipped = ExpandSlots ? null
            : "Shops were restocked within their existing slot counts; expansion was not requested.";

        return (after.ShopCounts, after.BPCounts);
    }

    private static string[] ResolveRegularCategory(int entry, string[] mainShopItems, string[] tmPool, string[] mintPool, bool randomizeAllShops, out bool flatRandom)
    {
        flatRandom = false;
        if (entry <= 7)
        {
            // Uhuru's own mart stays as it is, unless every shop was asked for.
            if (!pk3DS.Core.Modding.UhuruGuard.Active) return mainShopItems; // same mart, expanding across trial stages
            if (randomizeAllShops) { flatRandom = true; return []; }
            return null;
        }
        string locationName = entry < locations.Length ? locations[entry] : "";

        // Fixed-purpose shops keep their purpose.
        if (locationName.Contains("[X Items]")) return []; // fixed id list, non-null to mark "owned"
        if (locationName.Contains("[TMs]")) return tmPool.Length > 0 ? tmPool : [];
        if (locationName.Contains("[Mints]")) return mintPool.Length > 0 ? mintPool : null;

        var rotating = Competitive.CompetitiveDatabase.RotatingShopLists;
        if (rotating is { Length: > 0 })
        {
            // Count only the shops that actually take a rotating list, so the sequence does not
            // skip entries when a TM or X Item shop is passed over.
            int slot = 0;
            for (int i = 8; i < entry && i < locations.Length; i++)
            {
                string n = locations[i];
                if (!n.Contains("[X Items]") && !n.Contains("[TMs]") && !n.Contains("[Mints]")) slot++;
            }
            return rotating[slot % rotating.Length];
        }

        if (randomizeAllShops) { flatRandom = true; return []; }
        return null;
    }

    private static string[] ResolveBPCategory(int entry, bool randomizeAllShops, out bool flatRandom)
    {
        flatRandom = false;

        var rotating = Competitive.CompetitiveDatabase.RotatingShopLists;
        if (rotating is { Length: > 0 })
            return rotating[(RotatingRegularShopCount + entry) % rotating.Length];

        if (randomizeAllShops) { flatRandom = true; return []; }
        return null;
    }

    private static int RotatingRegularShopCount
    {
        get
        {
            int n = 0;
            for (int i = 8; i < locations.Length; i++)
            {
                string s = locations[i];
                if (!s.Contains("[X Items]") && !s.Contains("[TMs]") && !s.Contains("[Mints]")) n++;
            }
            return n;
        }
    }

    private static ushort GetBPPrice(int entry, bool flatRandom) => 0;

    private static byte[] ExpandMartSlots(
        byte[] data,
        string[][] regularCategoryFor, string[][] bpCategoryFor,
        bool[] flatRandom, bool[] flatRandomBP,
        int[] liveEntries, int[] liveEntriesBP)
    {
        ExpansionSkipped = null;

        // --- Regular entries ---
        {
            uint segmentTableOffset = BitConverter.ToUInt32(data, 0xC8);
            int rodataOffset = (int)BitConverter.ToUInt32(data, (int)segmentTableOffset + 0x0C);
            int offset = Util.IndexOfBytes(data, Signature, rodataOffset, 0) + Signature.Length;
            if (offset >= Signature.Length)
            {
                int[] targetCounts = new int[entries.Length];
                for (int i = 0; i < entries.Length; i++)
                {
                    if (i >= TrialStages) { targetCounts[i] = liveEntries[i]; continue; }
                    var cat = regularCategoryFor[i];
                    int wantedLen = flatRandom[i] ? FlatRandomExpandedSlots : cat?.Length ?? -1;
                    targetCounts[i] = wantedLen < 0 ? entries[i] : Math.Max(entries[i], Math.Min(wantedLen, MaxExpandedSlots));
                }

                for (int i = entries.Length - 1; i >= 0; i--)
                {
                    int grow = targetCounts[i] - liveEntries[i];
                    for (int g = 0; g < grow; g++)
                    {
                        int currentOfs = offset;
                        for (int j = 0; j < i; j++) currentOfs += 2 * liveEntries[j];
                        int insertionPoint = currentOfs + (liveEntries[i] * 2);

                        data = CROUtil.ExpandSegment(data, 'r', 2, insertionPoint, 0x01);
                        liveEntries[i]++;
                    }
                }
            }
            else
            {
                ExpansionSkipped = "The regular shop table could not be located in Shop.cro, so those " +
                                   "shops were left at their existing slot counts.";
            }
        }

        // --- BP entries (re-locate the BP signature fresh, since the regular-entry expansion
        // above may have shifted its position within the now-updated `data`) ---
        {
            uint segmentTableOffset = BitConverter.ToUInt32(data, 0xC8);
            int rodataOffset = (int)BitConverter.ToUInt32(data, (int)segmentTableOffset + 0x0C);
            int offsetBP = Util.IndexOfBytes(data, BPSignature, rodataOffset, 0) + BPSignature.Length;
            if (offsetBP >= BPSignature.Length)
            {
                int[] targetCountsBP = new int[entriesBP.Length];
                for (int i = 0; i < entriesBP.Length; i++)
                {
                    targetCountsBP[i] = liveEntriesBP[i];
                }

                for (int i = entriesBP.Length - 1; i >= 0; i--)
                {
                    int grow = targetCountsBP[i] - liveEntriesBP[i];
                    for (int g = 0; g < grow; g++)
                    {
                        int currentOfs = offsetBP;
                        for (int j = 0; j < i; j++) currentOfs += 4 * liveEntriesBP[j];
                        int insertionPoint = currentOfs + (liveEntriesBP[i] * 4);

                        data = CROUtil.ExpandSegment(data, 'r', 4, insertionPoint, 0x00);
                        liveEntriesBP[i]++;
                    }
                }
            }
        }

        return data;
    }

    private static string[] BuildMintPool(string[] itemNames)
    {
        var mints = new List<string>();
        if (itemNames == null) return [];

        foreach (string nm in itemNames)
        {
            if (string.IsNullOrWhiteSpace(nm)) continue;
            // "Lonely Mint", "Adamant Mint", ... - the noun is always the last word.
            if (nm.EndsWith(" Mint", StringComparison.OrdinalIgnoreCase) && !mints.Contains(nm))
                mints.Add(nm);
        }
        return mints.ToArray();
    }

    private static string[] BuildTMPool(string[] itemNames)
    {
        var tmNames = new List<string>();
        if (itemNames != null)
        {
            foreach (string nm in itemNames)
            {
                if (string.IsNullOrEmpty(nm) || nm.Length < 3) continue;
                if (nm.StartsWith("TM", StringComparison.OrdinalIgnoreCase) && char.IsDigit(nm[2]))
                    tmNames.Add(nm);
            }
        }
        var tmArr = tmNames.ToArray();
        Util.Shuffle(tmArr);
        return tmArr;
    }
}
