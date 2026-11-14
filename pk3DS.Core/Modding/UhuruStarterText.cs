#nullable enable

using System;
using System.Collections.Generic;

namespace pk3DS.Core.Modding;

/// <summary>
/// Keeps the starter-selection text of Uhuru Gift in step with the Gifts list.
/// Uhuru adds 54 extra starters after the three vanilla ones. In the story text they are
/// menu lines 18..44 (grass, fire, water; one per region) and 46..75 (special starters).
/// </summary>
public static class UhuruStarterText
{
    // Gifts list: 463..486 are the regional starters (Kanto, Johto, Hoenn, Sinnoh, Teselia, Kalos,
    // Galar, Paldea; grass/fire/water each; Alola is gifts 0..2), 487..516 are the specials.
    public const int FirstRegionalGift = 463;
    public const int FirstSpecialGift = 487;
    public const int LastGift = 516;

    // Text lines: three blocks of nine regions (Kanto..Paldea, Alola in 7th place), then the specials.
    public const int FirstRegionalLine = 18;
    public const int FirstSpecialLine = 46;
    public const int LastLine = 75;

    /// <summary>
    /// Rewrites the species names in the extra-starter lines. Returns true if any line changed.
    /// </summary>
    public static bool Update(string[] lines, IReadOnlyList<int> giftSpecies, string[] speciesNames)
    {
        if (lines == null || giftSpecies == null || speciesNames == null) return false;
        if (giftSpecies.Count <= LastGift || lines.Length <= LastLine) return false;

        bool changed = false;

        for (int type = 0; type < 3; type++)
        {
            // Alola: the three vanilla starters (gifts 0, 1, 2) sit in the 7th slot of each block.
            changed |= SetRegional(lines, FirstRegionalLine + (9 * type) + 6, giftSpecies[type], speciesNames);

            for (int region = 0; region < 8; region++)
            {
                int gift = FirstRegionalGift + (region * 3) + type;
                int slot = region < 6 ? region : region + 1; // skip Alola's slot
                changed |= SetRegional(lines, FirstRegionalLine + (9 * type) + slot, giftSpecies[gift], speciesNames);
            }
        }

        for (int i = 0; i <= LastGift - FirstSpecialGift; i++)
            changed |= SetSpecial(lines, FirstSpecialLine + i, giftSpecies[FirstSpecialGift + i], speciesNames);

        return changed;
    }

    // "Bulbasaur (Kanto)" -> "<new name> (Kanto)": the region in brackets stays, the name changes.
    private static bool SetRegional(string[] lines, int line, int species, string[] names)
    {
        if (species <= 0 || species >= names.Length) return false;
        string old = lines[line];
        int p = old.LastIndexOf(" (", StringComparison.Ordinal);
        string text = names[species] + (p >= 0 ? old[p..] : string.Empty);
        if (text == old) return false;
        lines[line] = text;
        return true;
    }

    // Special starters carry notes like "(Gorra Original, no evoluciona)" that only fit the original
    // species, so the line is left alone when it already names the species and is the plain name otherwise.
    private static bool SetSpecial(string[] lines, int line, int species, string[] names)
    {
        if (species <= 0 || species >= names.Length) return false;
        string name = names[species];
        if (lines[line].Contains(name, StringComparison.Ordinal)) return false;
        lines[line] = name;
        return true;
    }
}
