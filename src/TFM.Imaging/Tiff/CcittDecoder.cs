using System.Buffers;
using System.Buffers.Binary;

namespace TFM.Imaging.Tiff;

/// <summary>
/// Decodes CCITT fax data (ITU-T T.4 one and two-dimensional, T.6) into packed 1-bit rows, with
/// the same parameters and meaning as a PDF CCITTFaxDecode filter, so the result is exactly what
/// a PDF consumer would draw from the same data and <see cref="CcittParameters"/>.
/// </summary>
/// <remarks>
/// Each line is decoded into a list of changing elements (the positions where the colour flips),
/// which serves both as the reference line for the next two-dimensional line and as the runs to
/// paint, so pixels are written a run at a time rather than one by one. Every run and position is
/// checked against the line width and the data length, so damaged data ends in
/// <see cref="ImagingErrorKind.Corrupt"/> rather than an endless loop or an out of range write.
/// </remarks>
internal static class CcittDecoder
{
    private const int ModePass = 1;
    private const int ModeHorizontal = 2;
    private const int ModeVertical0 = 6;
    private const int ModeExtension = 10;

    /// <summary>
    /// Decodes <paramref name="rows"/> lines of <paramref name="width"/> pixels into
    /// <paramref name="output"/>, <paramref name="stride"/> bytes per row. Black pixels are written
    /// as 1 when <see cref="CcittParameters.BlackIs1"/> is set, otherwise as 0; padding bits at
    /// the end of each row are 0.
    /// </summary>
    public static void Decode(ReadOnlySpan<byte> data, int width, int rows, CcittParameters parameters, Span<byte> output, int stride)
    {
        int rowBytes = (width + 7) >> 3;
        if (width <= 0 || rows < 0 || stride < rowBytes || output.Length < (long)stride * rows)
            throw new ArgumentException("The output does not fit the image.");

        // A line has at most one change per pixel; three more slots hold the sentinels that let
        // the reference line search stop without a bounds check.
        var reference = ArrayPool<int>.Shared.Rent(width + 3);
        var coding = ArrayPool<int>.Shared.Rent(width + 3);
        try
        {
            int k = parameters.K;
            bool alignFirst = parameters.EncodedByteAlign && (k < 0 || !parameters.EndOfLine);
            var reader = new BitReader(data);
            int referenceCount = 0;
            SetSentinels(reference, 0, width);

            for (int row = 0; row < rows; row++)
            {
                // With EncodedByteAlign and no end of line codes every line starts on a byte. When
                // end of line codes are used, the T.4 fill bits sit before each one, and the zero
                // skipping of the end of line search consumes them wherever the line ended.
                if (alignFirst)
                    reader.AlignToByte();

                if (reader.TryReadEndOfLine())
                {
                    // In T.6 an end of line code at the start of a line is the end of the data; in
                    // T.4 a second one in a row starts the return to control at the end of a page.
                    if (k < 0 || reader.TryReadEndOfLine())
                        throw Corrupt($"The fax data ends after {row} of {rows} rows.");
                }

                bool twoDimensional = k < 0;
                if (k > 0)
                    twoDimensional = reader.ReadBit() == 0;

                int count = twoDimensional
                    ? DecodeTwoDimensional(ref reader, reference, coding, width)
                    : DecodeOneDimensional(ref reader, coding, width);

                if (reader.IsPastEnd)
                    throw Corrupt($"The fax data ends after {row} of {rows} rows.");

                Paint(coding, count, output.Slice(row * stride, rowBytes), width, parameters.BlackIs1);

                (reference, coding) = (coding, reference);
                referenceCount = count;
                SetSentinels(reference, referenceCount, width);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(reference);
            ArrayPool<int>.Shared.Return(coding);
        }
    }

    private static int DecodeOneDimensional(ref BitReader reader, int[] changes, int width)
    {
        int count = 0;
        int a0 = 0;
        bool white = true;
        while (a0 < width)
        {
            a0 += reader.ReadRun(white, width);
            if (a0 > width)
                throw Corrupt("A fax run goes past the end of its line.");
            if (a0 < width)
                AddChange(changes, ref count, a0);
            white = !white;
        }

        return count;
    }

    private static int DecodeTwoDimensional(ref BitReader reader, int[] reference, int[] changes, int width)
    {
        int count = 0;
        int a0 = -1;
        bool white = true;
        int i = 0;

        while (a0 < width)
        {
            // b1 is the first change on the reference line to the right of a0 whose colour is the
            // opposite of a0's. Changes alternate colour starting with white to black, so even
            // indexes are changes to black and odd indexes changes to white.
            int parity = white ? 0 : 1;
            while (reference[i] <= a0 || (i & 1) != parity)
                i++;
            int b1 = reference[i];
            int b2 = reference[i + 1];
            int start = a0 < 0 ? 0 : a0;

            int entry = ModeCodes[reader.Peek(7)];
            int mode = entry >> 4;
            reader.Skip(entry & 0xF);

            switch (mode)
            {
                case ModePass:
                    a0 = b2;
                    break;

                case ModeHorizontal:
                {
                    int a1 = start + reader.ReadRun(white, width);
                    int a2 = a1 + reader.ReadRun(!white, width);
                    if (a2 > width)
                        throw Corrupt("A fax run goes past the end of its line.");
                    if (a1 < width)
                        AddChange(changes, ref count, a1);
                    if (a2 < width)
                        AddChange(changes, ref count, a2);
                    a0 = a2;
                    break;
                }

                case >= ModeVertical0 - 3 and <= ModeVertical0 + 3:
                {
                    int a1 = b1 + mode - ModeVertical0;
                    if (a1 < start || a1 > width)
                        throw Corrupt("A fax vertical code points outside its line.");
                    if (a1 < width)
                        AddChange(changes, ref count, a1);
                    a0 = a1;
                    white = !white;

                    // A left vertical code can put a0 before b1, so the next b1 may be the change
                    // just before this one. Changes are strictly increasing, so one step back is
                    // as far as it can be.
                    if (i > 0)
                        i--;
                    break;
                }

                case ModeExtension:
                    throw ImagingException.Unsupported(ImageFormat.Tiff, "The fax data uses an uncompressed mode extension, which is not supported.");

                default:
                    throw Corrupt("The fax data has an invalid two-dimensional code.");
            }
        }

        return count;
    }

    /// <summary>
    /// Records a colour change. A change at the same position as the previous one cancels it, so
    /// the list stays strictly increasing, as the reference line search relies on.
    /// </summary>
    private static void AddChange(int[] changes, ref int count, int position)
    {
        if (count > 0 && changes[count - 1] == position)
            count--;
        else
            changes[count++] = position;
    }

    private static void SetSentinels(int[] changes, int count, int width)
    {
        changes[count] = width;
        changes[count + 1] = width;
        changes[count + 2] = width;
    }

    /// <summary>Fills a row from its changes: white first, then alternating runs.</summary>
    private static void Paint(int[] changes, int count, Span<byte> row, int width, bool blackIs1)
    {
        row.Fill(blackIs1 ? (byte)0x00 : (byte)0xFF);
        for (int c = 0; c < count; c += 2)
        {
            int end = c + 1 < count ? changes[c + 1] : width;
            FillBits(row, changes[c], end, blackIs1);
        }

        int padding = (8 - (width & 7)) & 7;
        if (padding != 0)
            row[^1] &= (byte)(0xFF << padding);
    }

    private static void FillBits(Span<byte> row, int from, int to, bool set)
    {
        if (from >= to)
            return;

        int first = from >> 3;
        int last = (to - 1) >> 3;
        byte firstMask = (byte)(0xFF >> (from & 7));
        byte lastMask = (byte)(0xFF << (7 - ((to - 1) & 7)));

        if (first == last)
        {
            Apply(ref row[first], (byte)(firstMask & lastMask), set);
            return;
        }

        Apply(ref row[first], firstMask, set);
        row[(first + 1)..last].Fill(set ? (byte)0xFF : (byte)0x00);
        Apply(ref row[last], lastMask, set);
    }

    private static void Apply(ref byte value, byte mask, bool set) => value = set ? (byte)(value | mask) : (byte)(value & ~mask);

    private static ImagingException Corrupt(string message) => ImagingException.Corrupt(ImageFormat.Tiff, message);

    /// <summary>Reads bits most significant first, reading zeros past the end so lookahead never fails.</summary>
    private ref struct BitReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private long _position;

        /// <summary>Whether more bits have been consumed than the data holds.</summary>
        public readonly bool IsPastEnd => _position > (long)_data.Length * 8;

        /// <summary>The next <paramref name="count"/> bits (at most 25), without consuming them.</summary>
        public readonly int Peek(int count)
        {
            long byteIndex = _position >> 3;
            uint word;
            if (byteIndex + 4 <= _data.Length)
            {
                word = BinaryPrimitives.ReadUInt32BigEndian(_data[(int)byteIndex..]);
            }
            else
            {
                word = 0;
                for (int b = 0; b < 4; b++)
                {
                    long at = byteIndex + b;
                    word = (word << 8) | (at < _data.Length ? _data[(int)at] : 0u);
                }
            }

            return (int)((word << (int)(_position & 7)) >> (32 - count));
        }

        public void Skip(int count) => _position += count;

        public int ReadBit()
        {
            int bit = Peek(1);
            _position++;
            return bit;
        }

        public void AlignToByte() => _position = (_position + 7) & ~7L;

        /// <summary>
        /// Consumes an end of line code (eleven or more zeros, then a one) if one is next. Extra
        /// zeros are T.4 fill bits. A run of zeros reaching the end of the data is not consumed.
        /// </summary>
        public bool TryReadEndOfLine()
        {
            int next = Peek(12);
            if (next == 1)
            {
                _position += 12;
                return true;
            }

            if (next != 0)
                return false;

            long end = (long)_data.Length * 8;
            long position = _position + 12;
            while (position < end && ((_data[(int)(position >> 3)] >> (7 - (int)(position & 7))) & 1) == 0)
                position++;
            if (position >= end)
                return false;

            _position = position + 1;
            return true;
        }

        /// <summary>Reads one run length: any make-up codes, then a terminating code.</summary>
        public int ReadRun(bool white, int width)
        {
            int total = 0;
            while (true)
            {
                int entry = white ? WhiteCodes[Peek(12)] : BlackCodes[Peek(13)];
                if (entry == 0)
                    throw Corrupt($"The fax data has an invalid {(white ? "white" : "black")} run code.");

                _position += entry & 0xF;
                int run = entry >> 4;
                total += run;
                if (total > width)
                    throw Corrupt("A fax run is longer than its line.");
                if (run < 64)
                    return total;
            }
        }
    }

    /// <summary>
    /// Builds a lookup table indexed by the next <paramref name="bits"/> bits, whose entries are
    /// the run length shifted left 4 bits plus the code length, or 0 for no valid code.
    /// </summary>
    private static int[] BuildRunTable(int bits, bool white)
    {
        var table = new int[1 << bits];
        var terminating = white ? WhiteTerminating : BlackTerminating;
        for (int run = 0; run < terminating.Length; run++)
            AddCode(table, bits, terminating[run], run);

        var makeUp = white ? WhiteMakeUp : BlackMakeUp;
        for (int i = 0; i < makeUp.Length; i++)
            AddCode(table, bits, makeUp[i], (i + 1) * 64);

        for (int i = 0; i < ExtendedMakeUp.Length; i++)
            AddCode(table, bits, ExtendedMakeUp[i], 1792 + i * 64);

        return table;
    }

    private static int[] BuildModeTable()
    {
        var table = new int[1 << 7];
        AddCode(table, 7, "0001", ModePass);
        AddCode(table, 7, "001", ModeHorizontal);
        AddCode(table, 7, "1", ModeVertical0);
        AddCode(table, 7, "011", ModeVertical0 + 1);
        AddCode(table, 7, "000011", ModeVertical0 + 2);
        AddCode(table, 7, "0000011", ModeVertical0 + 3);
        AddCode(table, 7, "010", ModeVertical0 - 1);
        AddCode(table, 7, "000010", ModeVertical0 - 2);
        AddCode(table, 7, "0000010", ModeVertical0 - 3);
        AddCode(table, 7, "0000001", ModeExtension);
        return table;
    }

    private static void AddCode(int[] table, int bits, string code, int value)
    {
        int length = code.Length;
        int prefix = Convert.ToInt32(code, 2) << (bits - length);
        for (int fill = 0; fill < 1 << (bits - length); fill++)
        {
            // The T.4 code tables are prefix free; a clash means a typing error in them.
            if (table[prefix | fill] != 0)
                throw new InvalidOperationException($"The fax code {code} clashes with another code.");
            table[prefix | fill] = (value << 4) | length;
        }
    }

    // ITU-T T.4 tables 2 and 3: terminating codes for runs 0 to 63, make-up codes for 64 to 1728,
    // and the make-up codes for 1792 to 2560 shared by both colours.

    private static readonly string[] WhiteTerminating =
    [
        "00110101", "000111", "0111", "1000", "1011", "1100", "1110", "1111",
        "10011", "10100", "00111", "01000", "001000", "000011", "110100", "110101",
        "101010", "101011", "0100111", "0001100", "0001000", "0010111", "0000011", "0000100",
        "0101000", "0101011", "0010011", "0100100", "0011000", "00000010", "00000011", "00011010",
        "00011011", "00010010", "00010011", "00010100", "00010101", "00010110", "00010111", "00101000",
        "00101001", "00101010", "00101011", "00101100", "00101101", "00000100", "00000101", "00001010",
        "00001011", "01010010", "01010011", "01010100", "01010101", "00100100", "00100101", "01011000",
        "01011001", "01011010", "01011011", "01001010", "01001011", "00110010", "00110011", "00110100"
    ];

    private static readonly string[] WhiteMakeUp =
    [
        "11011", "10010", "010111", "0110111", "00110110", "00110111", "01100100", "01100101",
        "01101000", "01100111", "011001100", "011001101", "011010010", "011010011", "011010100", "011010101",
        "011010110", "011010111", "011011000", "011011001", "011011010", "011011011", "010011000", "010011001",
        "010011010", "011000", "010011011"
    ];

    private static readonly string[] BlackTerminating =
    [
        "0000110111", "010", "11", "10", "011", "0011", "0010", "00011",
        "000101", "000100", "0000100", "0000101", "0000111", "00000100", "00000111", "000011000",
        "0000010111", "0000011000", "0000001000", "00001100111", "00001101000", "00001101100", "00000110111", "00000101000",
        "00000010111", "00000011000", "000011001010", "000011001011", "000011001100", "000011001101", "000001101000", "000001101001",
        "000001101010", "000001101011", "000011010010", "000011010011", "000011010100", "000011010101", "000011010110", "000011010111",
        "000001101100", "000001101101", "000011011010", "000011011011", "000001010100", "000001010101", "000001010110", "000001010111",
        "000001100100", "000001100101", "000001010010", "000001010011", "000000100100", "000000110111", "000000111000", "000000100111",
        "000000101000", "000001011000", "000001011001", "000000101011", "000000101100", "000001011010", "000001100110", "000001100111"
    ];

    private static readonly string[] BlackMakeUp =
    [
        "0000001111", "000011001000", "000011001001", "000001011011", "000000110011", "000000110100", "000000110101", "0000001101100",
        "0000001101101", "0000001001010", "0000001001011", "0000001001100", "0000001001101", "0000001110010", "0000001110011", "0000001110100",
        "0000001110101", "0000001110110", "0000001110111", "0000001010010", "0000001010011", "0000001010100", "0000001010101", "0000001011010",
        "0000001011011", "0000001100100", "0000001100101"
    ];

    private static readonly string[] ExtendedMakeUp =
    [
        "00000001000", "00000001100", "00000001101", "000000010010", "000000010011", "000000010100", "000000010101",
        "000000010110", "000000010111", "000000011100", "000000011101", "000000011110", "000000011111"
    ];

    // Static initialisers run in textual order, so these come after the code lists they read.
    private static readonly int[] WhiteCodes = BuildRunTable(12, true);
    private static readonly int[] BlackCodes = BuildRunTable(13, false);
    private static readonly int[] ModeCodes = BuildModeTable();
}
