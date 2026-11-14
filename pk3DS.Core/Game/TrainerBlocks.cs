namespace pk3DS.Core;

public static class TrainerBlocks
{
    // Uhuru layout: trdata = 5 blocks of `names` trainers, trpoke = 7 blocks, and newer versions append the same
    // number of extra trainers to the end of BOTH archives. So trpoke - trdata is always 2 * names.
    public static int DetectBaseCount(int names, int trdataCount, int trpokeCount)
        => trpokeCount > trdataCount && (trpokeCount - trdataCount) % 2 == 0 && trdataCount >= TrdataBlocks * ((trpokeCount - trdataCount) / 2)
            ? (trpokeCount - trdataCount) / 2 : 0; // `names` is ignored: a translated text file may carry extra names for the new trainers

    // Index into trdata for trpoke entry i, or -1 when that entry shares another block's trdata record (blocks 5/6).
    // Extra trainers (i >= 7 * b) pair trpoke[i] with trdata[5 * b + (i - 7 * b)].
    public static int TrdIndex(int i, int b)
        => b <= 0 || i < TrdataBlocks * b ? i : i >= TrpokeBlocks * b ? TrdataBlocks * b + (i - TrpokeBlocks * b) : -1;

    public static string Label(int index, int baseCount)
        => baseCount <= 0 || index < baseCount ? "" : index >= TrpokeBlocks * baseCount ? " [New]" : $" [B{index / baseCount}]";

    public const int TrdataBlocks = 5, TrpokeBlocks = 7;

    public static int Block(int index, int baseCount) => baseCount > 0 ? index / baseCount : 0;

    public static int BaseId(int index, int baseCount) => baseCount > 0 ? index % baseCount : index;

    public static int TrdataBlockFor(int trpokeBlock) => trpokeBlock switch { 5 => 3, 6 => 4, _ => trpokeBlock };

    public static readonly string[] BlockNames =
    [
        "B0 Basic (mode 0)", "B1 Mega/Z Unlocked (mode 1)", "B2 Difficulty Up (mode 2)", "B3 Spicy (modes 3, 5)",
        "B4 Balanced Spicy (mode 4)", "B5 Inferno (mode 6)", "B6 Balanced Inferno (mode 7)",
    ];

    public static int TeamCount(int fileLength) => fileLength / 0x20;

    public static int TeamSizeOverride(int teamLength, int trdataCount) => teamLength != trdataCount ? teamLength : 0;

    public static readonly int[] UhuruPwtTrainers =
    [
        3, 4, 5, 20, 27, 44, 45, 46, 51, 53, 57, 66, 67, 69, 85, 86,
        87, 91, 103, 107, 123, 127, 128, 129, 130, 131, 140, 142, 143, 144, 145, 146,
        147, 148, 149, 150, 151, 152, 153, 154, 155, 156, 157, 158, 159, 160, 161, 162,
        163, 164, 165, 166, 176, 179, 183, 203, 204, 225, 226, 234, 244, 247, 249, 250,
        267, 268, 281, 294, 295, 304, 328, 329, 336, 345, 350, 351, 352, 354, 355, 356,
        357, 358, 359, 360, 370, 377, 378, 385, 387, 389, 396, 397, 398, 399, 400, 401,
        402, 403, 404, 405, 406, 407, 408, 410, 413, 414, 417, 418, 419, 423, 435, 467,
        470, 477, 478, 479, 483, 484, 489, 490, 494, 495, 496, 502, 503, 504, 505, 507,
        508, 523, 541, 542, 543, 546, 558, 559, 560, 562, 572, 573, 580, 623, 644, 645,
        647, 650,
    ];
}
