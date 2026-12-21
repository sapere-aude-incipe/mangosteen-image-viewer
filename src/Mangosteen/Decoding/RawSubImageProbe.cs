using Mangosteen.Core;
using System.Buffers.Binary;
using System.IO;

namespace Mangosteen.Decoding;

/// <summary>
/// Some TIFF-based RAW files (DNGs from VueScan and from many cameras) store a small
/// thumbnail as the first image and the real picture in a sub-image (SubIFD). WIC and
/// libvips read only the first image, so they would show the thumbnail as if it were the
/// whole picture. This probe finds the real picture, so those results can be rejected, and
/// reads the tags needed to render a linear (already demosaiced) DNG.
/// </summary>
internal static class RawSubImageProbe
{
    private const ushort NewSubFileTypeTag = 254;
    private const ushort ImageWidthTag = 256;
    private const ushort ImageLengthTag = 257;
    private const ushort BitsPerSampleTag = 258;
    private const ushort CompressionTag = 259;
    private const ushort PhotometricTag = 262;
    private const ushort OrientationTag = 274;
    private const ushort SamplesPerPixelTag = 277;
    private const ushort PlanarConfigurationTag = 284;
    private const ushort SubIfdsTag = 330;
    private const ushort SampleFormatTag = 339;
    private const ushort LinearizationTableTag = 50712;
    private const ushort BlackLevelTag = 50714;
    private const ushort BlackLevelDeltaHTag = 50715;
    private const ushort BlackLevelDeltaVTag = 50716;
    private const ushort WhiteLevelTag = 50717;
    private const ushort ColorMatrix1Tag = 50721;
    private const ushort ReductionMatrix1Tag = 50725;
    private const ushort AsShotNeutralTag = 50728;
    private const ushort AsShotWhiteXyTag = 50729;
    private const ushort BaselineExposureTag = 50730;
    private const int MaxEntriesPerIfd = 4096;
    private const int MaxSubIfds = 32;
    private const int MaxArrayValues = 64;

    /// <summary>
    /// Throws when <paramref name="width"/> x <paramref name="height"/> is only the thumbnail of a
    /// RAW file whose full image is in a sub-image, so the decoder registry tries the next decoder.
    /// </summary>
    public static void ThrowIfOnlyThumbnail(string path, int width, int height, string decoderName)
    {
        if (!ImageFileExtensions.RawImageExtensions.Contains(ImageFileExtensions.NormalizeExtension(path)))
        {
            return;
        }

        if (TryGetMainImageSize(path) is not { } main || !IsThumbnailOf(width, height, main))
        {
            return;
        }

        throw new InvalidDataException(
            $"{decoderName} only read the {width}x{height} thumbnail; the full image is {main.Width}x{main.Height}.");
    }

    internal static bool IsThumbnailOf(int width, int height, PixelSize main)
    {
        // Compare long sides so an orientation swap does not matter.
        long decodedLong = Math.Max(width, height);
        long mainLong = Math.Max(main.Width, main.Height);
        return decodedLong * 3 < mainLong * 2;
    }

    /// <summary>
    /// The size of the full-resolution image when the first image is marked as a reduced-resolution
    /// thumbnail and a larger full-resolution image is in a sub-image; otherwise null.
    /// </summary>
    public static PixelSize? TryGetMainImageSize(string path)
    {
        return TryRead(path) is { } layout ? new PixelSize(layout.Main.Width, layout.Main.Height) : null;
    }

    internal static PixelSize? TryGetMainImageSize(Stream stream)
    {
        return TryRead(stream) is { } layout ? new PixelSize(layout.Main.Width, layout.Main.Height) : null;
    }

    public static SubImageLayout? TryRead(string path)
    {
        try
        {
            return Read(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Like <see cref="TryRead(string)"/>, but a file that cannot be read throws instead of returning null.</summary>
    internal static SubImageLayout? Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        return TryRead(stream);
    }

    internal static SubImageLayout? TryRead(Stream stream)
    {
        if (stream.Length < 8)
        {
            return null;
        }

        var reader = new TiffReader(stream);
        Span<byte> header = stackalloc byte[8];
        if (!reader.TryReadAt(0, header))
        {
            return null;
        }

        bool bigEndian;
        if (header[0] == 'I' && header[1] == 'I') bigEndian = false;
        else if (header[0] == 'M' && header[1] == 'M') bigEndian = true;
        else return null;

        reader.BigEndian = bigEndian;
        long firstIfd;
        switch (reader.U16(header[2..]))
        {
            case 42:
                firstIfd = reader.U32(header[4..]);
                break;
            case 43 when reader.U16(header[4..]) == 8:
                // BigTIFF, which files over 4 GB need: 64-bit offsets, the first one at byte 8.
                Span<byte> bigOffset = stackalloc byte[8];
                if (!reader.TryReadAt(8, bigOffset)) return null;
                reader.IsBigTiff = true;
                firstIfd = (long)reader.U64(bigOffset);
                break;
            default:
                return null;
        }

        if (!reader.TryReadIfd(firstIfd, out var first) ||
            ((long)first.GetScalar(NewSubFileTypeTag) & 1) == 0)
        {
            return null; // the first image is the real picture
        }

        IfdFields? best = null;
        var bestIndex = -1;
        var subIfds = first.GetArray(SubIfdsTag, MaxSubIfds);
        for (var index = 0; index < subIfds.Length; index++)
        {
            if (!reader.TryReadIfd((long)subIfds[index], out var sub) ||
                sub.GetScalar(NewSubFileTypeTag) != 0 ||
                sub.Width <= 0 || sub.Height <= 0)
            {
                continue;
            }

            if (best is null || (long)sub.Width * sub.Height > (long)best.Width * best.Height)
            {
                best = sub;
                bestIndex = index;
            }
        }

        if (best is null || (long)best.Width * best.Height <= (long)first.Width * first.Height)
        {
            return null;
        }

        var samples = (int)best.GetScalar(SamplesPerPixelTag, 1);
        return new SubImageLayout(
            SubIfdIndex: bestIndex,
            Main: new SubImage(
                best.Width,
                best.Height,
                samples,
                BitsPerSample: (int)best.GetScalar(BitsPerSampleTag, 1),
                SampleFormat: (int)best.GetScalar(SampleFormatTag, 1),
                Compression: (int)best.GetScalar(CompressionTag, 1),
                Photometric: (int)best.GetScalar(PhotometricTag),
                PlanarConfiguration: (int)best.GetScalar(PlanarConfigurationTag, 1),
                HasLinearizationTable: best.Has(LinearizationTableTag),
                HasBlackLevelDeltas: best.Has(BlackLevelDeltaHTag) || best.Has(BlackLevelDeltaVTag),
                BlackLevel: best.GetArray(BlackLevelTag, MaxArrayValues),
                WhiteLevel: best.GetArray(WhiteLevelTag, MaxArrayValues)),
            Orientation: (int)first.GetScalar(OrientationTag, 1),
            ColorMatrix1: first.GetArray(ColorMatrix1Tag, MaxArrayValues),
            ReductionMatrix1: first.GetArray(ReductionMatrix1Tag, MaxArrayValues),
            AsShotNeutral: first.GetArray(AsShotNeutralTag, MaxArrayValues),
            AsShotWhiteXy: first.GetArray(AsShotWhiteXyTag, MaxArrayValues),
            BaselineExposure: first.GetArray(BaselineExposureTag, 1) is [var exposure] ? exposure : 0);
    }

    internal sealed record SubImageLayout(
        int SubIfdIndex,
        SubImage Main,
        int Orientation,
        double[] ColorMatrix1,
        double[] ReductionMatrix1,
        double[] AsShotNeutral,
        double[] AsShotWhiteXy,
        double BaselineExposure);

    internal sealed record SubImage(
        int Width,
        int Height,
        int SamplesPerPixel,
        int BitsPerSample,
        int SampleFormat,
        int Compression,
        int Photometric,
        int PlanarConfiguration,
        bool HasLinearizationTable,
        bool HasBlackLevelDeltas,
        double[] BlackLevel,
        double[] WhiteLevel);

    private sealed class IfdFields(Dictionary<ushort, double[]> values, HashSet<ushort> present)
    {
        public int Width => (int)Math.Min(int.MaxValue, GetScalar(ImageWidthTag));

        public int Height => (int)Math.Min(int.MaxValue, GetScalar(ImageLengthTag));

        public bool Has(ushort tag) => present.Contains(tag);

        public double GetScalar(ushort tag, double fallback = 0)
        {
            return values.TryGetValue(tag, out var array) && array.Length > 0 ? array[0] : fallback;
        }

        public double[] GetArray(ushort tag, int maxValues)
        {
            return values.TryGetValue(tag, out var array) && array.Length <= maxValues ? array : [];
        }
    }

    private sealed class TiffReader(Stream stream)
    {
        // Tags whose values are needed; arrays longer than MaxArrayValues (strip tables and the
        // like) are only recorded as present.
        private static readonly HashSet<ushort> WantedTags =
        [
            NewSubFileTypeTag, ImageWidthTag, ImageLengthTag, BitsPerSampleTag, CompressionTag, PhotometricTag,
            OrientationTag, SamplesPerPixelTag, PlanarConfigurationTag, SubIfdsTag, SampleFormatTag,
            BlackLevelTag, WhiteLevelTag, ColorMatrix1Tag, ReductionMatrix1Tag, AsShotNeutralTag,
            AsShotWhiteXyTag, BaselineExposureTag
        ];

        public bool BigEndian { get; set; }

        public bool IsBigTiff { get; set; }

        public ushort U16(ReadOnlySpan<byte> bytes) =>
            BigEndian ? BinaryPrimitives.ReadUInt16BigEndian(bytes) : BinaryPrimitives.ReadUInt16LittleEndian(bytes);

        public uint U32(ReadOnlySpan<byte> bytes) =>
            BigEndian ? BinaryPrimitives.ReadUInt32BigEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes);

        public ulong U64(ReadOnlySpan<byte> bytes) =>
            BigEndian ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes);

        public bool TryReadAt(long offset, Span<byte> buffer)
        {
            if (offset < 0 || offset > stream.Length - buffer.Length)
            {
                return false;
            }

            stream.Position = offset;
            stream.ReadExactly(buffer);
            return true;
        }

        public bool TryReadIfd(long offset, out IfdFields fields)
        {
            fields = new IfdFields([], []);
            // BigTIFF widens the entry count, each entry's value count and its value or offset to 8 bytes.
            var countSize = IsBigTiff ? 8 : 2;
            var entrySize = IsBigTiff ? 20 : 12;
            var inlineSize = IsBigTiff ? 8 : 4;
            Span<byte> countBytes = stackalloc byte[countSize];
            if (offset < 8 || !TryReadAt(offset, countBytes))
            {
                return false;
            }

            var entryCount = IsBigTiff ? U64(countBytes) : U16(countBytes);
            if (entryCount == 0 || entryCount > MaxEntriesPerIfd)
            {
                return false;
            }

            var count = (int)entryCount;
            var entries = new byte[count * entrySize];
            if (!TryReadAt(offset + countSize, entries))
            {
                return false;
            }

            var values = new Dictionary<ushort, double[]>();
            var present = new HashSet<ushort>();
            for (var i = 0; i < count; i++)
            {
                var entry = entries.AsSpan(i * entrySize, entrySize);
                var tag = U16(entry);
                present.Add(tag);
                if (!WantedTags.Contains(tag))
                {
                    continue;
                }

                var type = U16(entry[2..]);
                var valueCount = IsBigTiff ? U64(entry[4..]) : U32(entry[4..]);
                var value = entry[(entrySize - inlineSize)..];
                if (valueCount == 0 || valueCount > MaxArrayValues || GetTypeSize(type) is not (> 0 and var size))
                {
                    continue;
                }

                var byteCount = (int)valueCount * size;
                var data = new byte[byteCount];
                if (byteCount <= inlineSize)
                {
                    value[..byteCount].CopyTo(data);
                }
                else if (!TryReadAt(IsBigTiff ? (long)U64(value) : U32(value), data))
                {
                    continue;
                }

                values[tag] = Decode(type, (int)valueCount, data);
            }

            fields = new IfdFields(values, present);
            return true;
        }

        private static int GetTypeSize(ushort type) => type switch
        {
            1 or 6 or 7 => 1,      // BYTE, SBYTE, UNDEFINED
            3 or 8 => 2,           // SHORT, SSHORT
            4 or 9 or 11 or 13 => 4, // LONG, SLONG, FLOAT, IFD
            5 or 10 or 12 => 8,    // RATIONAL, SRATIONAL, DOUBLE
            16 or 17 or 18 => 8,   // LONG8, SLONG8, IFD8 (BigTIFF)
            _ => 0
        };

        private double[] Decode(ushort type, int count, byte[] data)
        {
            var result = new double[count];
            for (var i = 0; i < count; i++)
            {
                result[i] = type switch
                {
                    1 or 7 => data[i],
                    6 => (sbyte)data[i],
                    3 => U16(data.AsSpan(i * 2)),
                    8 => (short)U16(data.AsSpan(i * 2)),
                    4 or 13 => U32(data.AsSpan(i * 4)),
                    9 => (int)U32(data.AsSpan(i * 4)),
                    11 => BitConverter.Int32BitsToSingle((int)U32(data.AsSpan(i * 4))),
                    5 => Ratio(U32(data.AsSpan(i * 8)), U32(data.AsSpan(i * 8 + 4))),
                    10 => Ratio((int)U32(data.AsSpan(i * 8)), (int)U32(data.AsSpan(i * 8 + 4))),
                    12 => BitConverter.Int64BitsToDouble(BigEndian
                        ? BinaryPrimitives.ReadInt64BigEndian(data.AsSpan(i * 8))
                        : BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(i * 8))),
                    16 or 18 => U64(data.AsSpan(i * 8)),
                    17 => (long)U64(data.AsSpan(i * 8)),
                    _ => 0
                };
            }

            return result;
        }

        private static double Ratio(double numerator, double denominator) => denominator == 0 ? 0 : numerator / denominator;
    }
}
