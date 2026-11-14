#nullable enable
using System;
using System.Linq;

namespace pk3DS.Core.Modding;

public static class TMCompat
{
    private const int BitsOffset = 0x28;

    public static int[] FromSlots(ushort[] before, ushort[] after)
    {
        var r = new int[after.Length];
        for (int i = 0; i < after.Length; i++)
            r[i] = i < before.Length && before[i] == after[i] ? i : Array.IndexOf(before, after[i]);
        return r;
    }

    public static string? PassiveRefusal(ushort[] before, ushort[] after)
    {
        if (!PassiveGuard.Enabled) return null;
        var from = FromSlots(before, after);
        for (int i = 0; i < after.Length; i++)
        {
            bool touchesPassives = i >= PassiveGuard.TmCap ? i >= before.Length || after[i] != before[i] : from[i] >= PassiveGuard.TmCap;
            if (touchesPassives) return $"{PassiveGuard.TmCapReason} TM{i + 1:00} cannot be changed or take a move from a slot above {PassiveGuard.TmCap}.";
        }
        return null;
    }

    public static int Remap(byte[][] garcFiles, int[] fromSlot)
    {
        int len = garcFiles[0].Length;
        var entries = garcFiles.Select((f, i) => (f, i)).Where(x => x.f.Length == len).ToList();
        int changed = 0;
        foreach (var (f, _) in entries)
        {
            var old = f.AsSpan(BitsOffset, 16).ToArray();
            bool Get(int s) => (old[s >> 3] & (1 << (s & 7))) != 0;
            int slots = PassiveGuard.Enabled ? PassiveGuard.TmCap : 128; // bytes 0x35-0x37 are passives then
            for (int s = 0; s < fromSlot.Length && s < slots; s++)
            {
                bool v = fromSlot[s] < 0 ? Get(s) : Get(fromSlot[s]);
                if (v) f[BitsOffset + (s >> 3)] |= (byte)(1 << (s & 7)); else f[BitsOffset + (s >> 3)] &= (byte)~(1 << (s & 7));
            }
            if (!f.AsSpan(BitsOffset, 16).SequenceEqual(old)) changed++;
        }
        SyncMaster(garcFiles);
        return changed;
    }

    public static void SyncMaster(byte[][] garcFiles)
    {
        int len = garcFiles[0].Length, last = garcFiles.Length - 1;
        var entries = garcFiles.Take(last).Where(f => f.Length == len).ToList();
        bool grew = garcFiles[last].Length < entries.Count * len;
        if (grew)
            garcFiles[last] = new byte[entries.Count * len];
        byte[] oldMaster = grew ? null : (byte[])garcFiles[last].Clone();
        for (int j = 0; j < entries.Count; j++)
            Array.Copy(entries[j], 0, garcFiles[last], j * len, len);
        if (oldMaster != null && len == 84)
            SyncDifficultyAbilities(oldMaster, garcFiles[last], entries.Count, len);
    }

    // Uhuru keeps a second, packed copy of stats/types/abilities for 262 species after the personal entries
    // (a 16-bit index array, then 20-byte records: stats 0-5, types 6-7, abilities 12-14). Switching to Balanced
    // Spicy makes the game load THAT copy over the personal data, so an ability changed only in the normal
    // entry shows up everywhere except Spicy modes. Only abilities that were actually edited are copied, so the
    // difficulty's own ability changes stay for every species the user did not touch.
    private static void SyncDifficultyAbilities(byte[] oldMaster, byte[] master, int entryCount, int len)
    {
        try
        {
            int tail = entryCount * len;
            if (master.Length <= tail + 40) return;
            int tailLen = master.Length - tail;
            int arrLen = -1, recCount = 0;
            for (int k = 0; k <= 64 && arrLen < 0; k++)
            {
                int cand = 2 * (entryCount + k);
                if (cand >= tailLen) break;
                int max = 0;
                for (int q = 0; q < cand / 2; q++) max = Math.Max(max, BitConverter.ToUInt16(master, tail + 2 * q));
                if (max > 0 && cand + 20 * max == tailLen) { arrLen = cand; recCount = max; }
            }
            if (arrLen < 0) return; // another Uhuru layout: leave the table alone

            int recBase = tail + arrLen;
            for (int p = 1; p < entryCount; p++)
            {
                int v = BitConverter.ToUInt16(master, tail + 2 * p);
                if (v < 1 || v > recCount) continue;
                int eo = p * len;
                if (oldMaster.Length < eo + len) continue;
                int ro = recBase + (v - 1) * 20;
                for (int slot = 0; slot < 3; slot++)
                {
                    int oldA = oldMaster[eo + 0x18 + slot] | (((oldMaster[eo + 0x53] >> slot) & 1) << 8);
                    int newA = master[eo + 0x18 + slot] | (((master[eo + 0x53] >> slot) & 1) << 8);
                    if (oldA == newA || newA > 255) continue; // untouched, or an id the 8-bit record cannot hold
                    master[ro + 12 + slot] = (byte)newA;
                }
            }
        }
        catch { /* never break saving over this */ }
    }
}
