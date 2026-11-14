using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using pk3DS.Core.Structures;

namespace pk3DS.Core.Randomizers;

/// <summary>Writes a plain-text list of how every Pokemon evolves, marking what the evolution options changed.</summary>
public static class EvolutionLog
{
    public readonly record struct Evo(int Method, int Argument, int Species, int Form, int Level);

    // What the argument of each Ultra Sun/Moon evolution method means (same table the Evolution Editor uses):
    // 0 none, 1 level, 2 item, 3 move, 4 species, 5 beauty, 6 type, 7 game version.
    private static readonly int[] ArgumentKind =
    [
        0, 0, 0, 0, 1, 0, 2, 0, 2, 1, 1, 1, 1, 1, 1, 1, 5, 2, 2, 2, 2, 3, 4, 1, 1, 0, 0, 0,
        1, 6, 1, 1, 1, 1, 1, 1, 7, 7, 7, 1, 1, 1, 2,
    ];

    private static readonly string[] MethodText =
    [
        "", "subir de nivel con mucha amistad", "subir de nivel con amistad, por la mañana", "subir de nivel con amistad, por la noche",
        "subir de nivel", "intercambio", "intercambio con objeto equipado", "intercambio por su pareja (Shelmet/Karrablast)",
        "usar objeto", "subir de nivel (Ataque > Defensa)", "subir de nivel (Ataque = Defensa)", "subir de nivel (Ataque < Defensa)",
        "subir de nivel (azar < 5)", "subir de nivel (azar > 5)", "subir de nivel (rama Ninjask)", "subir de nivel (rama Shedinja)",
        "subir de nivel con belleza", "usar objeto (macho)", "usar objeto (hembra)", "subir de nivel con objeto equipado, de día",
        "subir de nivel con objeto equipado, de noche", "subir de nivel conociendo un movimiento", "subir de nivel con un Pokémon concreto en el equipo",
        "subir de nivel (macho)", "subir de nivel (hembra)", "subir de nivel en un lugar eléctrico", "subir de nivel en un bosque",
        "subir de nivel en un lugar frío", "subir de nivel con la 3DS boca abajo", "subir de nivel con 50 de afecto y un movimiento de tipo",
        "subir de nivel con un Pokémon de tipo en el equipo", "subir de nivel con lluvia en el mapa", "subir de nivel por la mañana",
        "subir de nivel por la noche", "subir de nivel (hembra, cambia de forma)", "sin uso", "subir de nivel (según versión, a cualquier hora)",
        "subir de nivel (según versión, de día)", "subir de nivel (según versión, de noche)", "subir de nivel en la cumbre",
        "subir de nivel al atardecer", "subir de nivel (agujero de gusano)", "usar objeto (agujero de gusano)",
    ];

    public static List<Evo>[] Snapshot(EvolutionSet[] evolutions)
    {
        var snap = new List<Evo>[evolutions.Length];
        for (int i = 0; i < evolutions.Length; i++)
        {
            snap[i] = [];
            if (evolutions[i]?.PossibleEvolutions == null) continue;
            foreach (var v in evolutions[i].PossibleEvolutions)
                if (v != null && v.Method > 0 && v.Species > 0)
                    snap[i].Add(new Evo(v.Method, v.Argument, v.Species, v.Form, v.Level));
        }
        return snap;
    }

    public static string Write(GameConfig cfg, List<Evo>[] before, string path, string header)
    {
        bool prevLogic = cfg.LogicInEnglish;
        cfg.LogicInEnglish = false; // names as they appear in the game
        try
        {
            string[] species = cfg.GetText(TextName.SpeciesNames);
            string[] items = cfg.GetText(TextName.ItemNames);
            string[] moves = cfg.GetText(TextName.MoveNames);
            string[] types = cfg.GetText(TextName.Types);
            string[][] altForms = cfg.Personal.GetFormList(species, cfg.MaxSpeciesID);
            string[] entryNames = cfg.Personal.GetPersonalEntryList(altForms, species, cfg.MaxSpeciesID, out _, out _);

            string Name(int i) => i > 0 && i < entryNames.Length && !string.IsNullOrWhiteSpace(entryNames[i]) ? entryNames[i] : $"#{i}";
            string Target(Evo e)
            {
                int idx = e.Species;
                if (e.Form > 0)
                {
                    int fi = cfg.Personal.GetFormIndex(e.Species, e.Form);
                    if (fi > 0 && fi != e.Species) idx = fi;
                }
                return Name(idx);
            }
            string Pick(string[] list, int i) => i >= 0 && i < list.Length && !string.IsNullOrWhiteSpace(list[i]) ? list[i] : $"#{i}";

            string Describe(Evo e)
            {
                string text = e.Method < MethodText.Length ? MethodText[e.Method] : $"método {e.Method}";
                int kind = e.Method < ArgumentKind.Length ? ArgumentKind[e.Method] : 0;
                string extra = kind switch
                {
                    2 => $": {Pick(items, e.Argument)}",
                    3 => $": {Pick(moves, e.Argument)}",
                    4 => $": {Name(e.Argument)}",
                    5 => $": {e.Argument}",
                    6 => $": {Pick(types, e.Argument)}",
                    _ => "",
                };
                string level = e.Level > 0 ? $" (nivel {e.Level})" : "";
                return text + extra + level;
            }

            var lines = new List<string>();
            lines.AddRange(header.Split('\n').Select(l => l.TrimEnd('\r')));
            lines.Add("");
            var cur = cfg.Evolutions;
            int total = 0, changed = 0, conflicts = 0;
            for (int i = 1; i < cur.Length; i++)
            {
                if (cur[i]?.PossibleEvolutions == null) continue;
                var now = cur[i].PossibleEvolutions.Where(v => v != null && v.Method > 0 && v.Species > 0)
                    .Select(v => new Evo(v.Method, v.Argument, v.Species, v.Form, v.Level)).ToList();
                if (now.Count == 0) continue;
                var old = before != null && i < before.Length ? before[i] : [];
                foreach (var e in now)
                {
                    total++;
                    string line = $"{Name(i)} -> {Target(e)}: {Describe(e)}";
                    // Same target counted against the old list: a method/level/item that differs is a change.
                    bool same = old.Any(o => o == e);
                    if (!same)
                    {
                        changed++;
                        var prev = old.FirstOrDefault(o => o.Species == e.Species && o.Form == e.Form);
                        line += prev.Species != 0 ? $"   [ANTES: {Describe(prev)}]" : "   [NUEVA]";
                    }
                    lines.Add(line);
                }

                // Two branches that trigger on exactly the same condition: the game can only take the first one.
                foreach (var grp in now.GroupBy(e => (e.Method, e.Argument, e.Level)).Where(gr => gr.Count() > 1))
                {
                    conflicts++;
                    lines.Add($"   !! AVISO: {Name(i)} tiene {grp.Count()} evoluciones con la misma condición ({string.Join(" / ", grp.Select(Target))}); solo ocurrirá la primera.");
                }
            }
            lines.Insert(lines.IndexOf("") + 1, $"{total} evoluciones; {changed} marcadas con [ANTES: ...] cambiaron respecto a antes de aplicar las opciones; {conflicts} avisos de ramas con la misma condición (busca \"AVISO\").");
            File.WriteAllLines(path, lines, new UTF8Encoding(true));
            return path;
        }
        finally
        {
            cfg.LogicInEnglish = prevLogic;
        }
    }
}
