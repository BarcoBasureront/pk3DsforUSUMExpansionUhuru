using System;
using System.Linq;

namespace pk3DS.Core;

public static partial class Legal
{
    private static bool IsPlaceholderName(string name)
    {
        string n = name.Trim();
        if (n.Contains("dummy", StringComparison.OrdinalIgnoreCase) || n.Contains("pad move", StringComparison.OrdinalIgnoreCase)) return true;
        if (!n.StartsWith("Move ", StringComparison.Ordinal) || n.Length <= 5) return false;
        for (int i = 5; i < n.Length; i++) if (!char.IsDigit(n[i])) return false;
        return true;
    }

    public static bool IsUsableMove(int id, string[] moveNames)
    {
        if (id <= 0 || moveNames == null || id >= moveNames.Length) return false;
        string name = moveNames[id];
        if (string.IsNullOrWhiteSpace(name) || name.Trim().All(c => c is '—' or '―' or '-')) return false;
        if (Array.IndexOf(Z_Moves, id) >= 0 || id is >= 743 and <= 774 or >= 921 and <= 953) return false;
        // Padding entries (e.g. "Move 987", "dummy pad move") are not real moves; Uhuru's ROM has ~65 of them after its last real move.
        if (IsPlaceholderName(name)) return false;
        return !name.StartsWith("Max ", StringComparison.Ordinal) && !name.StartsWith("G-Max ", StringComparison.Ordinal);
    }
}
