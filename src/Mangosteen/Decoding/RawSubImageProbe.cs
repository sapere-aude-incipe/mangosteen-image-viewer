using Mangosteen.Core;
using System.IO;

namespace Mangosteen.Decoding;

/// <summary>
/// Some TIFF-based RAW files (DNGs from VueScan and from many cameras) store a small
/// thumbnail as the first image and the real picture in a sub-image (SubIFD). WIC and
/// libvips read only the first image, so they would show the thumbnail as if it were the
/// whole picture. This probe finds the real picture's size so those results can be rejected.
/// </summary>
internal static class RawSubImageProbe
{
    private const ushort NewSubFileTypeTag = 254;
    private const ushort ImageWidthTag = 256;
    private const ushort ImageLengthTag = 257;
    private const ushort SubIfdsTag = 330;
    private const int MaxEntriesPerIfd = 4096;
    private const int MaxSubIfds = 32;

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
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            return TryGetMainImageSize(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static PixelSize? TryGetMainImageSize(Stream stream)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        if (stream.Length < 8)
        {
            return null;
        }

        var order = reader.ReadUInt16();
        bool bigEndian;
        if (order == 0x4949) bigEndian = false;      // "II"
        else if (order == 0x4D4D) bigEndian = true;  // "MM"
        else return null;

        if (ReadUInt16(reader, bigEndian) != 42)
        {
            return null; // not classic TIFF (BigTIFF RAW files are not handled here)
        }

        var firstIfd = ReadUInt32(reader, bigEndian);
        if (!TryReadIfd(reader, bigEndian, firstIfd, out var first) ||
            (first.NewSubFileType & 1) == 0)
        {
            return null; // the first image is the real picture
        }

        PixelSize? best = null;
        foreach (var offset in first.SubIfds.Take(MaxSubIfds))
        {
            if (!TryReadIfd(reader, bigEndian, offset, out var sub) || sub.NewSubFileType != 0 || sub.Width <= 0 || sub.Height <= 0)
            {
                continue;
            }

            if (best is not { } current || (long)sub.Width * sub.Height > (long)current.Width * current.Height)
            {
                best = new PixelSize(sub.Width, sub.Height);
            }
        }

        if (best is { } main && (long)main.Width * main.Height > (long)first.Width * first.Height)
        {
            return main;
        }

        return null;
    }

    private readonly record struct IfdInfo(uint NewSubFileType, int Width, int Height, IReadOnlyList<uint> SubIfds);

    private static bool TryReadIfd(BinaryReader reader, bool bigEndian, uint offset, out IfdInfo info)
    {
        info = default;
        var stream = reader.BaseStream;
        if (offset < 8 || offset + 2L > stream.Length)
        {
            return false;
        }

        stream.Position = offset;
        var count = ReadUInt16(reader, bigEndian);
        if (count == 0 || count > MaxEntriesPerIfd || offset + 2L + count * 12L > stream.Length)
        {
            return false;
        }

        uint newSubFileType = 0;
        var width = 0;
        var height = 0;
        IReadOnlyList<uint> subIfds = [];
        for (var i = 0; i < count; i++)
        {
            stream.Position = offset + 2L + i * 12L;
            var tag = ReadUInt16(reader, bigEndian);
            var type = ReadUInt16(reader, bigEndian);
            var valueCount = ReadUInt32(reader, bigEndian);
            switch (tag)
            {
                case NewSubFileTypeTag:
                    newSubFileType = ReadScalar(reader, bigEndian, type);
                    break;
                case ImageWidthTag:
                    width = (int)Math.Min(int.MaxValue, ReadScalar(reader, bigEndian, type));
                    break;
                case ImageLengthTag:
                    height = (int)Math.Min(int.MaxValue, ReadScalar(reader, bigEndian, type));
                    break;
                case SubIfdsTag:
                    subIfds = ReadOffsets(reader, bigEndian, type, valueCount);
                    break;
            }
        }

        info = new IfdInfo(newSubFileType, width, height, subIfds);
        return true;
    }

    // SHORT (3) values sit in the first two bytes of the value field; LONG (4) and IFD (13) use all four.
    private static uint ReadScalar(BinaryReader reader, bool bigEndian, ushort type)
    {
        return type == 3 ? ReadUInt16(reader, bigEndian) : ReadUInt32(reader, bigEndian);
    }

    private static IReadOnlyList<uint> ReadOffsets(BinaryReader reader, bool bigEndian, ushort type, uint count)
    {
        if ((type != 4 && type != 13) || count == 0 || count > MaxSubIfds)
        {
            return [];
        }

        if (count > 1)
        {
            var listOffset = ReadUInt32(reader, bigEndian);
            if (listOffset + count * 4L > reader.BaseStream.Length)
            {
                return [];
            }

            reader.BaseStream.Position = listOffset;
        }

        var offsets = new uint[count];
        for (var i = 0; i < count; i++)
        {
            offsets[i] = ReadUInt32(reader, bigEndian);
        }

        return offsets;
    }

    private static ushort ReadUInt16(BinaryReader reader, bool bigEndian)
    {
        var value = reader.ReadUInt16();
        return bigEndian ? (ushort)((value >> 8) | (value << 8)) : value;
    }

    private static uint ReadUInt32(BinaryReader reader, bool bigEndian)
    {
        var value = reader.ReadUInt32();
        return bigEndian ? System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(value) : value;
    }
}
