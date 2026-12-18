using Mangosteen.Core;
using Mangosteen.Decoding;
using Mangosteen.Rendering.Advanced;
using System.Buffers.Binary;
using System.IO;

namespace Mangosteen.Tests.Core;

[TestClass]
public sealed class RawSubImageProbeTests
{
    private const int FullWidth = 240;
    private const int FullHeight = 160;
    private const int ThumbWidth = 48;
    private const int ThumbHeight = 32;

    private string _directory = string.Empty;

    [TestInitialize]
    public void Initialize()
    {
        _directory = Path.Combine(Path.GetTempPath(), "mangosteen-dng-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_directory, recursive: true); } catch (IOException) { }
    }

    [TestMethod]
    public void FindsFullImageInSubIfd_LittleEndian()
    {
        using var stream = new MemoryStream(BuildDng(bigEndian: false, thumbnailFirst: true));
        Assert.AreEqual(new PixelSize(FullWidth, FullHeight), RawSubImageProbe.TryGetMainImageSize(stream));
    }

    [TestMethod]
    public void FindsFullImageInSubIfd_BigEndian()
    {
        using var stream = new MemoryStream(BuildDng(bigEndian: true, thumbnailFirst: true));
        Assert.AreEqual(new PixelSize(FullWidth, FullHeight), RawSubImageProbe.TryGetMainImageSize(stream));
    }

    [TestMethod]
    public void ReturnsNullWhenFirstImageIsTheFullImage()
    {
        using var stream = new MemoryStream(BuildDng(bigEndian: false, thumbnailFirst: false));
        Assert.IsNull(RawSubImageProbe.TryGetMainImageSize(stream));
    }

    [TestMethod]
    public void ReturnsNullForNonTiffAndTruncatedData()
    {
        using var jpeg = new MemoryStream([0xFF, 0xD8, 0xFF, 0xE0, 0, 0, 0, 0, 0, 0]);
        Assert.IsNull(RawSubImageProbe.TryGetMainImageSize(jpeg));

        var dng = BuildDng(bigEndian: false, thumbnailFirst: true);
        using var truncated = new MemoryStream(dng[..(dng.Length - 40)]);
        Assert.IsNull(RawSubImageProbe.TryGetMainImageSize(truncated));
    }

    [TestMethod]
    public void ThumbnailComparisonIgnoresOrientationAndSmallDifferences()
    {
        var main = new PixelSize(6000, 4000);
        Assert.IsTrue(RawSubImageProbe.IsThumbnailOf(256, 171, main));
        Assert.IsTrue(RawSubImageProbe.IsThumbnailOf(1024, 1536, main));
        Assert.IsFalse(RawSubImageProbe.IsThumbnailOf(4000, 6000, main));
        Assert.IsFalse(RawSubImageProbe.IsThumbnailOf(5976, 3984, main));
    }

    [TestMethod]
    public async Task VueScanStyleDng_DecodesFullImageNotThumbnail()
    {
        var path = Path.Combine(_directory, "scan.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true));
        using var registry = DecoderRegistry.CreateDefault();

        var metadata = await registry.LoadMetadataAsync(path, CancellationToken.None);
        Assert.AreEqual(FullWidth, metadata.Width);
        Assert.AreEqual(FullHeight, metadata.Height);

        using var preview = await registry.DecodeAsync(new ImageDecodeRequest(path, new PixelSize(1600, 1000)), CancellationToken.None);
        Assert.AreEqual(FullWidth, preview.Width);
        Assert.AreEqual(FullHeight, preview.Height);

        using var full = await registry.DecodeAsync(new ImageDecodeRequest(path, FullResolution: true), CancellationToken.None);
        Assert.AreEqual(FullWidth, full.Frames[0].Image.Width);
        Assert.AreEqual(FullHeight, full.Frames[0].Image.Height);
    }

    [TestMethod]
    public async Task ThumbnailOnlyDecodersRejectVueScanStyleDng()
    {
        var path = Path.Combine(_directory, "scan.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true));

        IImageDecoder[] decoders = [new WicRawPreviewImageDecoder(), new WicImageDecoder(), new VipsImageDecoder()];
        foreach (var decoder in decoders)
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(
                () => decoder.LoadMetadataAsync(path, CancellationToken.None),
                decoder.Name);
        }
    }

    [TestMethod]
    public async Task LargeVueScanStyleDng_StaysOffTheTiledRenderer()
    {
        var path = Path.Combine(_directory, "scan.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true));
        var metadata = new ImageMetadata(path, FullWidth, FullHeight, 1, "Magick.NET");

        var classification = LargeImageClassifier.Classify(metadata, path, decodedByteThreshold: 1);

        Assert.IsFalse(classification.UseAdvancedRenderer);
    }

    /// <summary>
    /// A minimal DNG. With <paramref name="thumbnailFirst"/> it is laid out like VueScan's:
    /// IFD0 is an 8-bit RGB thumbnail (NewSubFileType 1) and the 16-bit LinearRaw image is in a SubIFD.
    /// Otherwise IFD0 is the full image and the SubIFD a thumbnail.
    /// </summary>
    private static byte[] BuildDng(bool bigEndian, bool thumbnailFirst)
    {
        var thumbPixels = new byte[ThumbWidth * ThumbHeight * 3];
        for (var i = 0; i < thumbPixels.Length; i += 3) { thumbPixels[i] = 220; thumbPixels[i + 1] = 30; thumbPixels[i + 2] = 30; }

        var fullPixels = new byte[FullWidth * FullHeight * 6];
        for (var y = 0; y < FullHeight; y++)
        {
            for (var x = 0; x < FullWidth; x++)
            {
                var at = (y * FullWidth + x) * 6;
                Write16(fullPixels, at, 8000, bigEndian);
                Write16(fullPixels, at + 2, (ushort)(65535 * y / (FullHeight - 1)), bigEndian);
                Write16(fullPixels, at + 4, (ushort)(65535 * x / (FullWidth - 1)), bigEndian);
            }
        }

        var thumb = new ImageSpec(1, ThumbWidth, ThumbHeight, 8, 2, thumbPixels);
        var full = new ImageSpec(0, FullWidth, FullHeight, 16, 34892, fullPixels);
        var (first, second) = thumbnailFirst ? (thumb, full) : (full, thumb);

        var writer = new TiffWriter(bigEndian);
        var firstData = writer.Append(first.Pixels);
        var secondData = writer.Append(second.Pixels);

        // IFD0 needs the SubIFD's offset, so lay the SubIFD out first at a known position.
        var firstEntries = ImageEntries(first, firstData, extraDngTags: true);
        firstEntries.Add(new Entry(330, 4, [0]));
        firstEntries.Sort((a, b) => a.Tag.CompareTo(b.Tag)); // TIFF requires tags in order
        var firstIfdOffset = writer.Length;
        var secondIfdOffset = firstIfdOffset + writer.MeasureIfd(firstEntries);
        firstEntries[firstEntries.FindIndex(e => e.Tag == 330)] = new Entry(330, 4, [(uint)secondIfdOffset]);
        writer.WriteIfd(firstEntries);
        writer.WriteIfd(ImageEntries(second, secondData, extraDngTags: false));
        writer.SetFirstIfd(firstIfdOffset);
        return writer.ToArray();
    }

    private static List<Entry> ImageEntries(ImageSpec image, uint dataOffset, bool extraDngTags)
    {
        var entries = new List<Entry>
        {
            new(254, 4, [image.NewSubFileType]),
            new(256, 4, [(uint)image.Width]),
            new(257, 4, [(uint)image.Height]),
            new(258, 3, [image.Bits, image.Bits, image.Bits]),
            new(259, 3, [1]),
            new(262, 3, [image.Photometric]),
            new(273, 4, [dataOffset]),
            new(277, 3, [3]),
            new(278, 4, [(uint)image.Height]),
            new(279, 4, [(uint)image.Pixels.Length]),
            new(284, 3, [1]),
        };
        if (image.Bits == 16)
        {
            entries.Add(new Entry(50717, 4, [65535])); // WhiteLevel
        }

        if (extraDngTags)
        {
            entries.Add(new Entry(50706, 1, [1, 4, 0, 0]));       // DNGVersion
            entries.Add(new Entry(50707, 1, [1, 1, 0, 0]));       // DNGBackwardVersion
            entries.Add(new Entry(50708, 2, "Test Scanner"u8.ToArray().Select(b => (uint)b).Append(0u).ToArray())); // UniqueCameraModel
            entries.Add(new Entry(50721, 10, [1, 1, 0, 1, 0, 1, 0, 1, 1, 1, 0, 1, 0, 1, 0, 1, 1, 1])); // ColorMatrix1 (identity)
            entries.Add(new Entry(50728, 5, [1, 1, 1, 1, 1, 1]));  // AsShotNeutral
            entries.Add(new Entry(50778, 3, [21]));                // CalibrationIlluminant1 D65
        }

        entries.Sort((a, b) => a.Tag.CompareTo(b.Tag));
        return entries;
    }

    private static void Write16(byte[] buffer, int at, ushort value, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(at), value);
        else BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(at), value);
    }

    private sealed record ImageSpec(uint NewSubFileType, int Width, int Height, uint Bits, uint Photometric, byte[] Pixels);

    // Values: BYTE/ASCII one per byte, SHORT/LONG one each, RATIONAL/SRATIONAL two (numerator, denominator).
    private sealed record Entry(ushort Tag, ushort Type, uint[] Values);

    private sealed class TiffWriter
    {
        private readonly bool _bigEndian;
        private readonly MemoryStream _stream = new();

        public TiffWriter(bool bigEndian)
        {
            _bigEndian = bigEndian;
            _stream.Write(bigEndian ? "MM"u8 : "II"u8);
            WriteU16(42);
            WriteU32(0);
        }

        public long Length => _stream.Length;

        public uint Append(byte[] data)
        {
            var offset = (uint)_stream.Length;
            _stream.Write(data);
            if (_stream.Length % 2 != 0) _stream.WriteByte(0);
            return offset;
        }

        public long MeasureIfd(List<Entry> entries)
        {
            return 2 + entries.Count * 12 + 4 + entries.Sum(e => Padded(Payload(e).Length));
        }

        public void WriteIfd(List<Entry> entries)
        {
            var ifdOffset = _stream.Length;
            var extraOffset = ifdOffset + 2 + entries.Count * 12 + 4;
            var extra = new MemoryStream();
            WriteU16((ushort)entries.Count);
            foreach (var entry in entries)
            {
                var payload = Payload(entry);
                WriteU16(entry.Tag);
                WriteU16(entry.Type);
                WriteU32((uint)(entry.Type is 5 or 10 ? entry.Values.Length / 2 : entry.Values.Length));
                if (payload.Length <= 4)
                {
                    _stream.Write(payload);
                    _stream.Write(new byte[4 - payload.Length]);
                }
                else
                {
                    WriteU32((uint)(extraOffset + extra.Length));
                    extra.Write(payload);
                    if (extra.Length % 2 != 0) extra.WriteByte(0);
                }
            }

            WriteU32(0);
            extra.Position = 0;
            extra.CopyTo(_stream);
        }

        public void SetFirstIfd(long offset)
        {
            _stream.Position = 4;
            WriteU32((uint)offset);
            _stream.Position = _stream.Length;
        }

        public byte[] ToArray() => _stream.ToArray();

        private static long Padded(int length) => length <= 4 ? 0 : length + (length % 2);

        private byte[] Payload(Entry entry)
        {
            var size = entry.Type switch { 1 or 2 => 1, 3 => 2, _ => 4 };
            var bytes = new byte[entry.Values.Length * size];
            for (var i = 0; i < entry.Values.Length; i++)
            {
                var span = bytes.AsSpan(i * size, size);
                switch (size)
                {
                    case 1: span[0] = (byte)entry.Values[i]; break;
                    case 2:
                        if (_bigEndian) BinaryPrimitives.WriteUInt16BigEndian(span, (ushort)entry.Values[i]);
                        else BinaryPrimitives.WriteUInt16LittleEndian(span, (ushort)entry.Values[i]);
                        break;
                    default:
                        if (_bigEndian) BinaryPrimitives.WriteUInt32BigEndian(span, entry.Values[i]);
                        else BinaryPrimitives.WriteUInt32LittleEndian(span, entry.Values[i]);
                        break;
                }
            }

            return bytes;
        }

        private void WriteU16(ushort value)
        {
            Span<byte> buffer = stackalloc byte[2];
            if (_bigEndian) BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
            else BinaryPrimitives.WriteUInt16LittleEndian(buffer, value);
            _stream.Write(buffer);
        }

        private void WriteU32(uint value)
        {
            Span<byte> buffer = stackalloc byte[4];
            if (_bigEndian) BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
            else BinaryPrimitives.WriteUInt32LittleEndian(buffer, value);
            _stream.Write(buffer);
        }
    }
}
