using System;
using System.Collections.Generic;
using System.Linq;
using pk3DS.Core;
using pk3DS.Core.Structures;
using pk3DS.Core.Structures.PersonalInfo;

namespace pk3DS.Core.Randomizers;

public class MoveRandomizer : IRandomizer
{
    //private readonly GameConfig Config;
    //private readonly int MaxMoveID;
    private readonly Move[] MoveData;
    private readonly PersonalInfo[] SpeciesStat;

    private readonly GenericRandomizer RandMove;
    private readonly HashSet<int> DefaultBannedMoves = [];

    public MoveRandomizer(GameConfig config)
    {
        var MaxMoveID = config?.Info?.MaxMoveID ?? 720;
        MoveData = config?.Moves ?? [];
        SpeciesStat = config?.Personal?.Table ?? [];

        string[] moveNames = Array.Empty<string>();
        try { moveNames = config?.GetText(TextName.MoveNames) ?? Array.Empty<string>(); } catch { }
        for (int i = 1; i < moveNames.Length && i <= MaxMoveID; i++)
        {
            // Flag 1 PP special moves so they cannot be randomized onto movesets/trainers
            if (MoveData != null && i < MoveData.Length && MoveData[i] != null && MoveData[i].PP == 1)
                DefaultBannedMoves.Add(i);
        }

        // Ban every id the usable-move rule rejects: Z, Max, G-Max, unnamed placeholders, ids past the names.
        // With no names loaded, fall back to the Z-move list alone, as before.
        for (int i = 1; i <= MaxMoveID; i++)
        {
            if (moveNames.Length > 0 && !Legal.IsUsableMove(i, moveNames))
                DefaultBannedMoves.Add(i);
        }
        if (moveNames.Length == 0)
        {
            foreach (int zm in Legal.Z_Moves)
            {
                DefaultBannedMoves.Add(zm);
            }
        }

        RandMove = new GenericRandomizer(Enumerable.Range(1, MaxMoveID).Where(i => !DefaultBannedMoves.Contains(i)).ToArray());
    }

    public void Execute()
    {
    }

    public bool rDMG = true;
    public int rDMGCount = 2;
    public bool rSTAB = true;
    public int rSTABCount = 2;
    public decimal rSTABPercent = 100;
    public IList<int> BannedMoves = [];

    public static readonly int[] FixedDamageMoves = [49, 82];

    private int loopctr;

    private int[] GetSpeciesTypes(int index) =>
        (index >= 0 && index < SpeciesStat.Length && SpeciesStat[index]?.Types != null)
            ? SpeciesStat[index].Types
            : [0];

    public int[] GetRandomLearnset(int index, int movecount) => GetRandomLearnset(GetSpeciesTypes(index), movecount);

    public int[] GetRandomLearnset(int[] Types, int movecount)
    {
        var oldSTABCount = rSTABCount;
        rSTABCount = (int)(rSTABPercent * movecount / 100);
        int[] moves = GetRandomMoveset(Types, movecount);
        rSTABCount = oldSTABCount;
        return moves;
    }

    public int[] GetRandomMoveset(int index, int movecount = 4) => GetRandomMoveset(GetSpeciesTypes(index), movecount);

    public int[] GetRandomMoveset(int[] Types, int movecount = 4)
    {
        loopctr = 0;
        const int maxLoop = 666;

        int[] moves;
        do { moves = GetRandomMoves(Types, movecount); }
        while (!IsMovesetMeetingRequirements(moves, movecount) && loopctr++ <= maxLoop);

        return moves;
    }

    private int[] GetRandomMoves(int[] Types, int movecount = 4)
    {
        int i = 0;
        int[] moves = new int[movecount];
        if (rSTAB)
        {
            int limit = Math.Min(rSTABCount, movecount);
            for (; i < limit; i++)
                moves[i] = GetRandomSTABMove(Types);
        }

        for (; i < moves.Length; i++) // remainder of moves
            moves[i] = RandMove.Next();
        return moves;
    }

    private int GetRandomSTABMove(int[] types)
    {
        int move;
        int tries = 0;
        do
        {
            move = RandMove.Next();
            if (++tries > 1000)
                return move;
        } while (move >= MoveData.Length || MoveData[move] == null || !types.Contains(MoveData[move].Type) || IsMoveBanned(move));
        return move;
    }

    private bool IsMovesetMeetingRequirements(int[] moves, int count)
    {
        if (rDMG && rDMGCount > moves.Count(move => move >= 0 && move < MoveData.Length && MoveData[move] != null && MoveData[move].Category != 0))
            return false;

        if (moves.Any(IsMoveBanned))
            return false;

        return moves.Distinct().Count() == count;
    }

    private bool IsMoveBanned(int move) => DefaultBannedMoves.Contains(move) || BannedMoves.Contains(move);

    // UPR-ZX's "good damaging" rule: power x hits of 100+, or 50+ when the move is accurate (90%+) or never misses.
    public bool IsGoodDamaging(int move)
    {
        if (move <= 0 || move >= MoveData.Length || MoveData[move] == null) return false;
        var m = MoveData[move];
        if (m.Category == 0 || m.Power <= 1) return false;
        int hits = Math.Max(1, (m.HitMin + m.HitMax + 1) / 2);
        int total = m.Power * hits;
        bool accurate = m.Accuracy >= 90 || m.Accuracy == 0;
        return total >= 100 || (total >= 50 && accurate);
    }

    // A random usable move not in `exclude`. With `goodDamagingOnly` it is a good damaging move, physical or
    // special following the species' Attack/Sp. Atk ratio; null when the pool has nothing left to give.
    public int GetRandomUsableMove(int speciesIndex, ICollection<int> exclude, bool goodDamagingOnly)
    {
        double physicalChance = 0.5;
        if (speciesIndex >= 0 && speciesIndex < SpeciesStat.Length && SpeciesStat[speciesIndex] != null)
        {
            var pi = SpeciesStat[speciesIndex];
            int sum = pi.ATK + pi.SPA;
            if (sum > 0) physicalChance = pi.ATK / (double)sum;
        }
        bool wantPhysical = Util.Rand.NextDouble() < physicalChance;

        int fallback = 0;
        for (int tries = 0; tries < 2000; tries++)
        {
            int move = RandMove.Next();
            if (IsMoveBanned(move) || exclude.Contains(move)) continue;
            if (!goodDamagingOnly) return move;
            if (!IsGoodDamaging(move)) continue;
            if (fallback == 0) fallback = move;
            if ((MoveData[move].Category == 1) == wantPhysical) return move;
        }
        return fallback;
    }

    public void ReorderMovesPower(IList<int> moves)
    {
        var data = moves.Select((Move, Index) => new { Index, Move, Data = (Move >= 0 && Move < MoveData.Length) ? MoveData[Move] : null });
        var powered = data.Where(z => z.Data != null && z.Data.Power > 1).ToList();
        var indexes = powered.ConvertAll(z => z.Index);
        var order = powered.OrderBy(z => z.Data.Power * Math.Max(1, (z.Data.HitMin + z.Data.HitMax) / 2m)).ToList();

        for (var i = 0; i < order.Count; i++)
            moves[indexes[i]] = order[i].Move;
    }

    private static readonly int[] firstMoves =
    [
        1,   // Pound
        40,  // Poison Sting
        52,  // Ember
        55,  // Water Gun
        64,  // Peck
        71,  // Absorb
        84,  // Thunder Shock
        98,  // Quick Attack
        122, // Lick
        141, // Leech Life

    ];

    private static readonly GenericRandomizer first = new(firstMoves);

    public static int GetRandomFirstMoveAny()
    {
        first.Reset();
        return first.Next();
    }

    public int GetRandomFirstMove(int index) => GetRandomFirstMove(GetSpeciesTypes(index));

    // Moves that make a poor level-1 move whatever their power (need a setup, a status, or only work in one case).
    private static readonly HashSet<int> NotFirstMoves = [165, 173, 237, 251, 252, 253, 263, 264, 265, 266, 270, 286, 371, 372, 386, 507];

    // A type's level-1 move is drawn from its weak attacks (power 20-60, from the move data in use), not from a fixed ten-move
    // list in which Leech Life was the only Bug move: nearly every Bug Pokemon opened with it.
    public int GetRandomFirstMove(int[] types)
    {
        var pool = new List<int>();
        for (int m = 1; m < MoveData.Length && m <= 728; m++)
        {
            if (m is >= 622 and <= 658) continue; // Z-Moves
            var d = MoveData[m];
            if (d == null || d.Category == 0 || d.Power < 20 || d.Power > 60) continue;
            if (!types.Contains(d.Type) || NotFirstMoves.Contains(m) || IsMoveBanned(m)) continue;
            pool.Add(m);
        }
        if (pool.Count > 0)
            return pool[Util.Rand.Next(pool.Count)];

        first.Reset();
        int ctr = 0;
        int move;
        do
        {
            move = first.Next();
            if (++ctr == firstMoves.Length)
                return move;
        } while (move >= MoveData.Length || MoveData[move] == null || !types.Contains(MoveData[move].Type));
        return move;
    }

    public bool SanitizeMovesetForBannedMoves(int[] moves, int index)
    {
        bool updated = false;
        for (int m = 0; m < moves.Length; m++)
        {
            if (!IsMoveBanned(moves[m]))
                continue;
            updated = true;
            moves[m] = GetRandomFirstMove(index);
        }

        return updated;
    }
}