using System;
using System.Collections.Generic;
using System.Linq;
using pk3DS.Core.Structures;

namespace pk3DS.Core.Randomizers;

/// <summary>
/// Brings the move data (type, category, power, accuracy, PP, priority) up to the current Scarlet/Violet values and,
/// optionally, to Pokemon Champions. Moves Champions does not include keep their Scarlet/Violet values.
/// Effect changes (secondary-effect chances, new flags) are not touched: only the numbers above, plus Rock Slide's flinch chance.
/// </summary>
public static class MoveUpdater
{
    // Letters and digits only, lower case, accents removed ("Cuchillada" == "cuchillada", "Pico Cañón" == "picocanon").
    private static string Norm(string s) =>
        string.Concat((s ?? "").Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => char.IsLetterOrDigit(c) && System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark)
            .Select(char.ToLowerInvariant));

    private static Dictionary<int, HashSet<string>> BuildNameSets()
    {
        var sets = new Dictionary<int, HashSet<string>>();
        foreach (var r in MoveUpdateData.ScarletViolet)
            sets[r.Id] = [Norm(r.Name)];
        foreach (var (id, names) in MoveUpdateData.LocalizedNames)
        {
            if (!sets.TryGetValue(id, out var set)) continue;
            foreach (var n in names) set.Add(Norm(n));
        }
        return sets;
    }

    // Names the games changed after Ultra Sun/Moon (Spanish "Amortiguador" -> "Ovocuración"): the move names in the game's own
    // language are brought to the current official ones. Only the original ids (up to #728) and only Spanish for now.
    public static List<(int Id, string Old, string New)> RenameMoves(string[] names, bool spanish)
    {
        var renames = new List<(int, string, string)>();
        if (names == null || !spanish) return renames;
        foreach (var (id, newName) in MoveUpdateData.SpanishNames)
        {
            if (id <= 0 || id >= names.Length || string.IsNullOrWhiteSpace(names[id])) continue;
            if (Norm(names[id]) == Norm(newName)) continue;
            renames.Add((id, names[id], newName));
            names[id] = newName;
        }
        return renames;
    }

    // Moves whose data in the source is only a placeholder (Nihil Light, #920: Showdown lists 100 power, Legends Z-A has 200):
    // the ROM's own values are kept.
    private static readonly HashSet<int> LeftAsIs = [920];

    public sealed record Result(int Updated, int Checked, int NameMismatch, bool NamesTrusted, List<string> Log);

    public static Result Apply(Move[] moves, string[] moveNames, bool champions, string[] typeNames = null)
    {
        var table = new Dictionary<int, (string Name, int Type, int Cat, int Power, int Acc, int PP, int Prio)>();
        foreach (var r in MoveUpdateData.ScarletViolet)
            table[r.Id] = (r.Name, r.Type, r.Cat, r.Power, r.Acc, r.PP, r.Prio);

        if (champions)
        {
            foreach (var c in MoveUpdateData.ChampionsChanges)
            {
                if (!table.TryGetValue(c.Id, out var m)) continue;
                table[c.Id] = (m.Name,
                    c.Type >= 0 ? c.Type : m.Type,
                    c.Cat >= 0 ? c.Cat : m.Cat,
                    c.Power >= 0 ? c.Power : m.Power,
                    c.Acc >= 0 ? c.Acc : m.Acc,
                    c.PP >= 0 ? c.PP : m.PP,
                    c.Prio != 99 ? c.Prio : m.Prio);
            }
        }

        // The ids are only trusted where the game's own move name agrees with the data's name (English, French,
        // German, Spanish or Italian). With any other language, only the original Ultra Sun/Moon range (ids up to 728) is updated.
        var nameSets = BuildNameSets();
        int comparable = 0, same = 0;
        if (moveNames is { Length: > 0 })
        {
            foreach (var (id, row) in table)
            {
                if (id >= moveNames.Length || id >= moves.Length || string.IsNullOrWhiteSpace(moveNames[id])) continue;
                comparable++;
                if (nameSets[id].Contains(Norm(moveNames[id]))) same++;
            }
        }
        bool namesUsable = comparable > 0 && same >= comparable * 0.8;

        var log = new List<string>();
        string TypeName(int t) => typeNames != null && t >= 0 && t < typeNames.Length && !string.IsNullOrWhiteSpace(typeNames[t]) ? typeNames[t] : "tipo " + t;
        string[] categoryNames = ["Estado", "Físico", "Especial"];
        int updated = 0, checkedCount = 0, mismatch = 0;
        foreach (var (id, row) in table.OrderBy(k => k.Key))
        {
            if (id <= 0 || id >= moves.Length || moves[id] == null) continue;
            if (LeftAsIs.Contains(id)) continue;
            if (namesUsable)
            {
                if (!nameSets[id].Contains(Norm(moveNames[id]))) { mismatch++; continue; }
            }
            else if (id > 728)
            {
                continue;
            }

            checkedCount++;
            var m = moves[id];
            bool changed = false;
            int oldType = m.Type, oldCat = m.Category, oldPower = m.Power, oldAcc = m.Accuracy, oldPP = m.PP, oldPrio = m.Priority, oldFlinch = m.Flinch;

            void Set<T>(Func<T> get, Action<T> set, T value) where T : IEquatable<T>
            {
                if (!get().Equals(value)) { set(value); changed = true; }
            }

            // Zeros mean "depends on the situation" (Low Kick, Gyro Ball...): those keep their own handling.
            if (row.Cat != 0 && row.Power > 1 && m.Power > 1) Set(() => m.Power, v => m.Power = v, row.Power);
            Set(() => m.Type, v => m.Type = v, row.Type);
            // Category only moves between physical and special (or stays), never turns a status move into an attack.
            if (m.Category != 0 && row.Cat != 0) Set(() => m.Category, v => m.Category = v, row.Cat);
            if (row.PP > 0) Set(() => m.PP, v => m.PP = v, row.PP);
            // Accuracy: the table says 0 for "never misses", but in the Gen 7 move data that is 101 (an accuracy of 0 would make
            // the move always fail). A move that already never misses keeps its own value.
            int newAcc = row.Acc == 0 ? 101 : row.Acc;
            Set(() => m.Accuracy, v => m.Accuracy = v, newAcc);
            if (m.Priority != (byte)(sbyte)row.Prio) { m.Priority = (byte)(sbyte)row.Prio; changed = true; }

            // Champions (December 2026): Rock Slide's flinch chance drops from 30% to 20%.
            if (champions && id == 157 && m.Flinch == 30) { m.Flinch = 20; changed = true; }

            if (changed)
            {
                updated++;
                var parts = new List<string>();
                if (m.Type != oldType) parts.Add($"tipo {TypeName(oldType)} -> {TypeName(m.Type)}");
                if (m.Category != oldCat) parts.Add($"categoría {categoryNames[Math.Min(oldCat, 2)]} -> {categoryNames[Math.Min(m.Category, 2)]}");
                if (m.Power != oldPower) parts.Add($"poder {oldPower} -> {m.Power}");
                if (m.Accuracy != oldAcc) parts.Add($"precisión {(oldAcc is 0 or > 100 ? "nunca falla" : oldAcc.ToString())} -> {(m.Accuracy is 0 or > 100 ? "nunca falla" : m.Accuracy.ToString())}");
                if (m.PP != oldPP) parts.Add($"PP {oldPP} -> {m.PP}");
                if (m.Priority != oldPrio) parts.Add($"prioridad {(sbyte)oldPrio} -> {(sbyte)m.Priority}");
                if (m.Flinch != oldFlinch) parts.Add($"retroceso {oldFlinch}% -> {m.Flinch}%");
                string shown = moveNames != null && id < moveNames.Length && !string.IsNullOrWhiteSpace(moveNames[id]) ? moveNames[id] : row.Name;
                if (parts.Count > 0) log.Add($"{shown} (#{id}): {string.Join(", ", parts)}");
            }
        }
        return new Result(updated, checkedCount, mismatch, namesUsable, log);
    }
}
