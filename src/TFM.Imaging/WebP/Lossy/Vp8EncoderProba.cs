// Ported from libwebp 1.6.0 src/enc/cost_enc.c, cost_enc.h, src/dsp/cost.c (GetResidualCost_C,
// SetResidualCoeffs_C), src/enc/token_enc.c, and the probability parts of src/enc/frame_enc.c
// (FinalizeTokenProbas) and src/enc/tree_enc.c (VP8WriteProbas).
// Copyright 2011 Google Inc. BSD-3-Clause, see THIRD-PARTY-NOTICES.txt at the repository root.

using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace TFM.Imaging.WebP.Lossy;

/// <summary>
/// The coefficient probabilities of a frame being encoded, the statistics they are derived from,
/// the level cost tables the rate-distortion decisions read, and libwebp's token buffer, which
/// records every coefficient bit with the slot of its probability so the partition can be written
/// once the final probabilities are known (VP8EncProba, VP8TBuffer).
/// </summary>
internal sealed class Vp8EncoderProba : IDisposable
{
    public const int NumTypes = Vp8Tables.NumTypes;
    public const int NumBands = Vp8Tables.NumBands;
    public const int NumCtx = Vp8Tables.NumContexts;
    public const int NumProbas = Vp8Tables.NumProbas;
    public const int MaxVariableLevel = 67;
    private const int CoeffCount = NumTypes * NumBands * NumCtx * NumProbas;
    private const int LevelCostSize = MaxVariableLevel + 1;

    // Token layout: bit 15 the bit, bit 14 set for a constant probability held in the low byte,
    // else the low 14 bits index Coeffs.
    private const int FixedProbaBit = 1 << 14;

    /// <summary>Coefficient probabilities, [type][band][context][node] flattened.</summary>
    public readonly byte[] Coeffs = ArrayPool<byte>.Shared.Rent(CoeffCount);

    // Per node: count of ones (low 16 bits) and total count (high 16 bits).
    private readonly uint[] _stats = ArrayPool<uint>.Shared.Rent(CoeffCount);

    // [type][band][context][level 0..67] flattened.
    private readonly ushort[] _levelCost = ArrayPool<ushort>.Shared.Rent(NumTypes * NumBands * NumCtx * LevelCostSize);
    private bool _disposed;
    private bool _dirty;

    private ushort[] _tokens = [];
    private int _tokenCount;

    public Vp8EncoderProba()
    {
        Vp8Tables.DefaultCoeffProbs.CopyTo(Coeffs);
        _stats.AsSpan(0, CoeffCount).Clear();
        _dirty = true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Index(int type, int band, int ctx) => NumProbas * (ctx + NumCtx * (band + NumBands * type));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int BitCost(int bit, int probability) =>
        bit == 0 ? Vp8EncoderTables.EntropyCost[probability] : Vp8EncoderTables.EntropyCost[255 - probability];

    // ---------------------------------------------------------------- level costs

    private static int LevelCostIndex(int type, int band, int ctx) => LevelCostSize * (ctx + NumCtx * (band + NumBands * type));

    private static int VariableLevelCost(int level, ReadOnlySpan<byte> probas)
    {
        var codes = Vp8EncoderTables.LevelCodes;
        int pattern = codes[2 * (level - 1)];
        int bits = codes[2 * (level - 1) + 1];
        int cost = 0;
        for (int i = 2; pattern != 0; i++)
        {
            if ((pattern & 1) != 0)
                cost += BitCost(bits & 1, probas[i]);
            bits >>= 1;
            pattern >>= 1;
        }

        return cost;
    }

    /// <summary>Recomputes the level cost tables if the probabilities changed (VP8CalculateLevelCosts).</summary>
    public void CalculateLevelCosts()
    {
        if (!_dirty)
            return;

        for (int type = 0; type < NumTypes; type++)
        {
            for (int band = 0; band < NumBands; band++)
            {
                for (int ctx = 0; ctx < NumCtx; ctx++)
                {
                    var p = Coeffs.AsSpan(Index(type, band, ctx), NumProbas);
                    var table = _levelCost.AsSpan(LevelCostIndex(type, band, ctx), LevelCostSize);
                    int cost0 = ctx > 0 ? BitCost(1, p[0]) : 0;
                    int costBase = BitCost(1, p[1]) + cost0;
                    table[0] = (ushort)(BitCost(0, p[1]) + cost0);
                    for (int v = 1; v <= MaxVariableLevel; v++)
                        table[v] = (ushort)(costBase + VariableLevelCost(v, p));
                }
            }
        }

        _dirty = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int LevelCost(int table, int level) =>
        Vp8EncoderTables.LevelFixedCosts[level] + _levelCost[table + (level > MaxVariableLevel ? MaxVariableLevel : level)];

    /// <summary>
    /// The cost in 1/256 bit of coding <paramref name="coeffs"/> (zigzag order levels) from position
    /// <paramref name="first"/> in context <paramref name="ctx0"/> (GetResidualCost_C).
    /// </summary>
    public int GetResidualCost(int ctx0, int type, int first, ReadOnlySpan<short> coeffs)
    {
        int last = LastNonZero(coeffs);
        var bands = Vp8Tables.Bands;
        int n = first;
        int p0 = Coeffs[Index(type, n, ctx0)];
        int t = LevelCostIndex(type, bands[n], ctx0);
        int cost = ctx0 == 0 ? BitCost(1, p0) : 0;

        if (last < 0)
            return BitCost(0, p0);

        for (; n < last; n++)
        {
            // The magnitude from the sign mask: a level's sign is as good as random, and
            // Math.Abs branches on it.
            int level = coeffs[n];
            int v = (level ^ (level >> 31)) - (level >> 31);
            int ctx = v >= 2 ? 2 : v;
            cost += LevelCost(t, v);
            t = LevelCostIndex(type, bands[n + 1], ctx);
        }

        // The last coefficient is always non-zero.
        int lastLevel = coeffs[n];
        int lastV = (lastLevel ^ (lastLevel >> 31)) - (lastLevel >> 31);
        cost += LevelCost(t, lastV);
        if (n < 15)
        {
            int ctx = lastV == 1 ? 1 : 2;
            cost += BitCost(0, Coeffs[Index(type, bands[n + 1], ctx)]);
        }

        return cost;
    }

    /// <summary>The last non-zero position of a block, or -1 (SetResidualCoeffs_C).</summary>
    public static int LastNonZero(ReadOnlySpan<short> coeffs) => LastNonZero(coeffs, Vector128.IsHardwareAccelerated);

    /// <summary>As above, with the vector path switched off when <paramref name="vectorised"/> is false, for tests.</summary>
    internal static int LastNonZero(ReadOnlySpan<short> coeffs, bool vectorised)
    {
        if (vectorised)
        {
            // Two compares give a bit per level; the highest bit set is the answer, and none is -1.
            // Looked for one level at a time, where the loop ends is anybody's guess.
            ref short first = ref MemoryMarshal.GetReference(coeffs[..16]);
            uint zeros = Vector128.Equals(Vector128.LoadUnsafe(ref first), Vector128<short>.Zero).ExtractMostSignificantBits()
                | Vector128.Equals(Vector128.LoadUnsafe(ref first, 8), Vector128<short>.Zero).ExtractMostSignificantBits() << 8;
            return 31 - BitOperations.LeadingZeroCount(~zeros & 0xFFFF);
        }

        for (int n = 15; n >= 0; n--)
        {
            if (coeffs[n] != 0)
                return n;
        }

        return -1;
    }

    // ---------------------------------------------------------------- statistics and tokens

    public void ResetStats() => Array.Clear(_stats);

    public void ClearTokens() => _tokenCount = 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RecordStats(int bit, int index)
    {
        uint p = _stats[index];
        // Halve the counts before the totals overflow 16 bits.
        if (p >= 0xFFFE0000u)
            p = ((p + 1u) >> 1) & 0x7FFF7FFFu;
        p += 0x00010000u + (uint)bit;
        _stats[index] = p;
    }

    private void Append(int token)
    {
        if (_tokenCount == _tokens.Length)
        {
            if (_tokenCount >= Array.MaxLength)
                throw ImagingException.LimitExceeded(ImageFormat.WebP, "The image produces too many VP8 tokens to encode.");
            int size = (int)Math.Min(Array.MaxLength, Math.Max(8192L, 2L * _tokens.Length));
            var grown = ArrayPool<ushort>.Shared.Rent(size);
            _tokens.AsSpan(0, _tokenCount).CopyTo(grown);
            if (_tokens.Length > 0)
                ArrayPool<ushort>.Shared.Return(_tokens);
            _tokens = grown;
        }

        _tokens[_tokenCount++] = (ushort)token;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool AddToken(bool bit, int probaIndex, int statsIndex)
    {
        int b = bit ? 1 : 0;
        Append((b << 15) | probaIndex);
        RecordStats(b, statsIndex);
        return bit;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddConstantToken(bool bit, int probability) => Append(((bit ? 1 : 0) << 15) | FixedProbaBit | probability);

    /// <summary>
    /// Records the tokens of one block and their statistics. Returns whether the block has a
    /// non-zero level (VP8RecordCoeffTokens).
    /// </summary>
    public bool RecordCoeffTokens(int ctx, int type, int first, ReadOnlySpan<short> coeffs)
    {
        var bands = Vp8Tables.Bands;
        int last = LastNonZero(coeffs);
        int n = first;
        // The statistics slot of a node is its probability slot, except where noted below.
        int baseId = Index(type, n, ctx);
        if (!AddToken(last >= 0, baseId, baseId))
            return false;

        while (n < 16)
        {
            int c = coeffs[n++];
            bool sign = c < 0;
            int v = sign ? -c : c;
            if (!AddToken(v != 0, baseId + 1, baseId + 1))
            {
                baseId = Index(type, bands[n], 0);
                continue;
            }

            if (!AddToken(v > 1, baseId + 2, baseId + 2))
            {
                baseId = Index(type, bands[n], 1);
            }
            else
            {
                if (!AddToken(v > 4, baseId + 3, baseId + 3))
                {
                    if (AddToken(v != 2, baseId + 4, baseId + 4))
                        AddToken(v == 4, baseId + 5, baseId + 5);
                }
                else if (!AddToken(v > 10, baseId + 6, baseId + 6))
                {
                    if (!AddToken(v > 6, baseId + 7, baseId + 7))
                    {
                        AddConstantToken(v == 6, 159);
                    }
                    else
                    {
                        AddConstantToken(v >= 9, 165);
                        AddConstantToken((v & 1) == 0, 145);
                    }
                }
                else
                {
                    int mask;
                    ReadOnlySpan<byte> tab;
                    int residue = v - 3;
                    // libwebp records the statistics of the cat5 / cat6 choice (node 10) in slot 9.
                    if (residue < (8 << 1))
                    {
                        AddToken(false, baseId + 8, baseId + 8);
                        AddToken(false, baseId + 9, baseId + 9);
                        residue -= 8 << 0;
                        mask = 1 << 2;
                        tab = Vp8Tables.Cat3;
                    }
                    else if (residue < (8 << 2))
                    {
                        AddToken(false, baseId + 8, baseId + 8);
                        AddToken(true, baseId + 9, baseId + 9);
                        residue -= 8 << 1;
                        mask = 1 << 3;
                        tab = Vp8Tables.Cat4;
                    }
                    else if (residue < (8 << 3))
                    {
                        AddToken(true, baseId + 8, baseId + 8);
                        AddToken(false, baseId + 10, baseId + 9);
                        residue -= 8 << 2;
                        mask = 1 << 4;
                        tab = Vp8Tables.Cat5;
                    }
                    else
                    {
                        AddToken(true, baseId + 8, baseId + 8);
                        AddToken(true, baseId + 10, baseId + 9);
                        residue -= 8 << 3;
                        mask = 1 << 10;
                        tab = Vp8Tables.Cat6;
                    }

                    for (int k = 0; mask != 0; k++, mask >>= 1)
                        AddConstantToken((residue & mask) != 0, tab[k]);
                }

                baseId = Index(type, bands[n], 2);
            }

            AddConstantToken(sign, 128);
            if (n == 16 || !AddToken(n <= last, baseId, baseId))
                return true;   // end of block
        }

        return true;
    }

    /// <summary>Writes the recorded tokens with the final probabilities (VP8EmitTokens).</summary>
    public void EmitTokens(Vp8BitWriter bw)
    {
        var tokens = _tokens.AsSpan(0, _tokenCount);
        foreach (ushort token in tokens)
        {
            int bit = (token >> 15) & 1;
            bw.PutBit(bit, (token & FixedProbaBit) != 0 ? token & 0xFF : Coeffs[token & 0x3FFF]);
        }
    }

    // ---------------------------------------------------------------- final probabilities

    private static int CalcTokenProba(int nb, int total) => nb != 0 ? 255 - nb * 255 / total : 255;

    private static int BranchCost(int nb, int total, int proba) => nb * BitCost(1, proba) + (total - nb) * BitCost(0, proba);

    /// <summary>
    /// Chooses each probability from the statistics where coding the update pays for itself, else
    /// keeps the default. Returns the bit cost of the updates (FinalizeTokenProbas).
    /// </summary>
    public int FinalizeTokenProbas()
    {
        var defaults = Vp8Tables.DefaultCoeffProbs;
        var updates = Vp8Tables.CoeffUpdateProbs;
        bool hasChanged = false;
        int size = 0;
        for (int i = 0; i < CoeffCount; i++)
        {
            uint stats = _stats[i];
            int nb = (int)(stats & 0xFFFF);
            int total = (int)((stats >> 16) & 0xFFFF);
            int updateProba = updates[i];
            int oldP = defaults[i];
            int newP = CalcTokenProba(nb, total);
            int oldCost = BranchCost(nb, total, oldP) + BitCost(0, updateProba);
            int newCost = BranchCost(nb, total, newP) + BitCost(1, updateProba) + 8 * 256;
            bool useNewP = oldCost > newCost;
            size += BitCost(useNewP ? 1 : 0, updateProba);
            if (useNewP)
            {
                Coeffs[i] = (byte)newP;
                hasChanged |= newP != oldP;
                size += 8 * 256;
            }
            else
            {
                Coeffs[i] = (byte)oldP;
            }
        }

        _dirty = hasChanged;
        return size;
    }

    /// <summary>Writes the probability updates of the frame header (VP8WriteProbas, without the skip flag).</summary>
    public void WriteProbas(Vp8BitWriter bw)
    {
        var defaults = Vp8Tables.DefaultCoeffProbs;
        var updates = Vp8Tables.CoeffUpdateProbs;
        for (int i = 0; i < CoeffCount; i++)
        {
            byte p0 = Coeffs[i];
            if (bw.PutBit(p0 != defaults[i], updates[i]))
                bw.PutBits(p0, 8);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        var tokens = _tokens;
        _tokens = [];
        if (tokens.Length > 0)
            ArrayPool<ushort>.Shared.Return(tokens);
        ArrayPool<byte>.Shared.Return(Coeffs);
        ArrayPool<uint>.Shared.Return(_stats);
        ArrayPool<ushort>.Shared.Return(_levelCost);
    }
}
