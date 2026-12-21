using Mangosteen.Core;
using Mangosteen.Decoding;
using Mangosteen.Rendering.Advanced;
using SkiaSharp;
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
    [DataRow(false)]
    [DataRow(true)]
    public void FindsFullImageInBigTiff(bool bigEndian)
    {
        using var stream = new MemoryStream(BuildDng(bigEndian, thumbnailFirst: true, VueScanInfrared, bigTiff: true));

        var layout = RawSubImageProbe.TryRead(stream);

        Assert.IsNotNull(layout);
        Assert.AreEqual(FullWidth, layout.Main.Width);
        Assert.AreEqual(FullHeight, layout.Main.Height);
        Assert.IsNotNull(LinearDngSource.CreateRecipe(layout));
    }

    [TestMethod]
    public void TruncatedBigTiffIsRejected()
    {
        var dng = BuildDng(bigEndian: false, thumbnailFirst: true, bigTiff: true);
        foreach (var length in new[] { 9, 16, 20, dng.Length - 40 })
        {
            using var truncated = new MemoryStream(dng[..length]);
            Assert.IsNull(RawSubImageProbe.TryRead(truncated), $"{length} bytes");
        }

        // A directory offset outside any possible file.
        dng.AsSpan(8, 8).Fill(0x7F);
        using var wild = new MemoryStream(dng);
        Assert.IsNull(RawSubImageProbe.TryRead(wild));
    }

    [TestMethod]
    public async Task BigTiffDng_DecodesFullImageNotThumbnail()
    {
        var path = Path.Combine(_directory, "huge.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true, VueScanInfrared, bigTiff: true));

        var pixel = await DecodeCentreAsync(path);

        Assert.AreEqual(188, pixel.Red, 2);
        Assert.AreEqual(124, pixel.Green, 2);
        Assert.AreEqual(255, pixel.Blue, 2);
    }

    [TestMethod]
    public async Task DngOverwrittenUnderTheSameName_ShowsTheNewScan()
    {
        var path = Path.Combine(_directory, "scan.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true, VueScanInfrared));
        Assert.AreEqual(188, (await DecodeCentreAsync(path)).Red, 2);

        var rescan = VueScanInfrared with { Pixel = static (x, y, band) => band == 1 ? (ushort)65535 : (ushort)0 };
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true, rescan));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));

        // Twice: the second open reuses libvips' cached load and must get the new one.
        for (var i = 0; i < 2; i++)
        {
            var pixel = await DecodeCentreAsync(path);
            Assert.AreEqual(0, pixel.Red, 2);
            Assert.AreEqual(255, pixel.Green, 2);
        }
    }

    [TestMethod]
    public void DngThatWasLockedIsRecognisedOnceItIsReadable()
    {
        var path = Path.Combine(_directory, "busy.dng");
        File.WriteAllBytes(path, BuildDng(bigEndian: false, thumbnailFirst: true, VueScanInfrared));
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.IsFalse(LinearDngSource.CanOpen(path));
        }

        Assert.IsTrue(LinearDngSource.CanOpen(path));
    }

    private static async Task<SKColor> DecodeCentreAsync(string path)
    {
        using var registry = DecoderRegistry.CreateDefault();
        using var full = await registry.DecodeAsync(new ImageDecodeRequest(path, FullResolution: true), CancellationToken.None);
        Assert.AreEqual("libvips", full.Metadata.DecoderName);
        using var bitmap = SKBitmap.FromImage(full.Frames[0].Image);
        Assert.AreEqual(FullWidth, bitmap.Width);
        return bitmap.GetPixel(FullWidth / 2, FullHeight / 2);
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
    public async Task WicRejectsTheThumbnailAndLibvipsReadsTheSubImage()
    {
        var path = Path.Combine(_directory, "scan.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true));

        IImageDecoder[] decoders = [new WicRawPreviewImageDecoder(), new WicImageDecoder()];
        foreach (var decoder in decoders)
        {
            await Assert.ThrowsExactlyAsync<InvalidDataException>(
                () => decoder.LoadMetadataAsync(path, CancellationToken.None),
                decoder.Name);
        }

        // libvips reads the sub-image itself, through LinearDngSource.
        var vips = await new VipsImageDecoder().LoadMetadataAsync(path, CancellationToken.None);
        Assert.AreEqual(FullWidth, vips.Width);
        Assert.AreEqual(FullHeight, vips.Height);
    }

    [TestMethod]
    public async Task LargeLinearDng_UsesTheTiledRenderer()
    {
        var path = Path.Combine(_directory, "scan.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true));
        var metadata = new ImageMetadata(path, FullWidth, FullHeight, 1, "libvips");

        Assert.IsTrue(LinearDngSource.CanOpen(path));
        Assert.IsTrue(LargeImageClassifier.Classify(metadata, path, decodedByteThreshold: 1).UseAdvancedRenderer);
    }

    [TestMethod]
    public async Task LargeMosaicDng_StaysOffTheTiledRenderer()
    {
        // A camera (colour filter array) DNG needs demosaicing, which only Magick.NET does here.
        var path = Path.Combine(_directory, "camera.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true, new DngOptions(Photometric: 32803)));
        var metadata = new ImageMetadata(path, FullWidth, FullHeight, 1, "Magick.NET");

        Assert.IsFalse(LinearDngSource.CanOpen(path));
        Assert.IsFalse(LargeImageClassifier.Classify(metadata, path, decodedByteThreshold: 1).UseAdvancedRenderer);
    }

    [TestMethod]
    public async Task VueScanInfraredDng_ShowsStoredColoursWithoutInfrared()
    {
        // Laid out like a VueScan scan from a Nikon LS-50: R, G, B and infrared planes, linear sRGB
        // colour matrix, a reduction matrix that drops infrared, and D65 as-shot white.
        var path = Path.Combine(_directory, "infrared.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true, VueScanInfrared));
        using var registry = DecoderRegistry.CreateDefault();

        using var full = await registry.DecodeAsync(new ImageDecodeRequest(path, FullResolution: true), CancellationToken.None);

        Assert.AreEqual("libvips", full.Metadata.DecoderName);
        Assert.AreEqual(FullWidth, full.Width);
        Assert.AreEqual(FullHeight, full.Height);
        using var bitmap = SKBitmap.FromImage(full.Frames[0].Image);
        var pixel = bitmap.GetPixel(FullWidth / 2, FullHeight / 2);
        // Linear 0.5 / 0.2 / 1.0 encoded as sRGB, untouched by the infrared plane (which is 0).
        Assert.AreEqual(188, pixel.Red, 2);
        Assert.AreEqual(124, pixel.Green, 2);
        Assert.AreEqual(255, pixel.Blue, 2);
    }

    [TestMethod]
    public async Task VueScanInfraredDng_PreviewAndTilesMatch()
    {
        var path = Path.Combine(_directory, "infrared.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true, VueScanInfrared));
        using var registry = DecoderRegistry.CreateDefault();
        using var preview = await registry.DecodeAsync(new ImageDecodeRequest(path, new PixelSize(120, 80)), CancellationToken.None);
        using var previewBitmap = SKBitmap.FromImage(preview.Frames[0].Image);
        var previewPixel = previewBitmap.GetPixel(previewBitmap.Width / 2, previewBitmap.Height / 2);

        var source = new VipsLargeImageSource();
        var metadata = await source.LoadMetadataAsync(path, CancellationToken.None);
        var pyramid = new ImagePyramid(metadata.Width, metadata.Height, tileSize: 128);
        var tile = await source.DecodeTileAsync(path, pyramid, new ImageTileKey(0, 0, 0), CancellationToken.None);
        source.ReleaseCachedData();

        Assert.AreEqual(FullWidth, metadata.Width);
        Assert.AreEqual(16, metadata.BitsPerChannel);
        Assert.AreEqual(ImageTilePixelFormat.Rgba16, tile.PixelFormat);
        // Tile pixel (10, 10), 16-bit little-endian RGBA; compare its high bytes with the preview.
        var at = ((10 * tile.Width) + 10) * 8;
        Assert.AreEqual(previewPixel.Red, tile.Pixels[at + 1], 2);
        Assert.AreEqual(previewPixel.Green, tile.Pixels[at + 3], 2);
        Assert.AreEqual(previewPixel.Blue, tile.Pixels[at + 5], 2);
    }

    [TestMethod]
    public async Task LinearDngOrientationTagRotatesTheSubImage()
    {
        var path = Path.Combine(_directory, "rotated.dng");
        await File.WriteAllBytesAsync(path, BuildDng(bigEndian: false, thumbnailFirst: true, new DngOptions(Orientation: 6)));
        using var registry = DecoderRegistry.CreateDefault();

        var metadata = await registry.LoadMetadataAsync(path, CancellationToken.None);

        Assert.AreEqual(FullHeight, metadata.Width);
        Assert.AreEqual(FullWidth, metadata.Height);
    }

    [TestMethod]
    public void UnsupportedLinearDngLayoutsFallBack()
    {
        // A fourth plane without a reduction matrix: nothing says which planes are colour.
        using var noReduction = new MemoryStream(BuildDng(bigEndian: false, thumbnailFirst: true, VueScanInfrared with { Reduction = null }));
        Assert.IsNull(LinearDngSource.CreateRecipe(RawSubImageProbe.TryRead(noReduction)!));

        using var mosaic = new MemoryStream(BuildDng(bigEndian: false, thumbnailFirst: true, new DngOptions(Photometric: 32803)));
        Assert.IsNull(LinearDngSource.CreateRecipe(RawSubImageProbe.TryRead(mosaic)!));
    }

    [TestMethod]
    public void VueScanColourMatricesLeaveColoursUnchanged()
    {
        using var stream = new MemoryStream(BuildDng(bigEndian: false, thumbnailFirst: true, VueScanInfrared));
        var recipe = LinearDngSource.CreateRecipe(RawSubImageProbe.TryRead(stream)!);

        Assert.IsNotNull(recipe);
        Assert.AreEqual(4, recipe.InputBands);
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 4; column++)
            {
                Assert.AreEqual(row == column ? 1.0 : 0.0, recipe.Matrix[row, column], 0.002, $"[{row},{column}]");
            }
        }
    }

    // The matrices from a real VueScan 9.8 DNG of a Nikon LS-50 scan.
    private static readonly DngOptions VueScanInfrared = new(
        Bands: 4,
        ColorMatrix: [32406, -15372, -4986, -9689, 18758, 415, 557, -2040, 10570, 0, 10000, 0],
        Reduction: [10000, 0, 0, 0, 0, 10000, 0, 0, 0, 0, 10000, 0],
        WhiteXy: true,
        Pixel: static (x, y, band) => band switch { 0 => 32768, 1 => 13107, 2 => 65535, _ => 0 });

    private sealed record DngOptions(
        int Bands = 3,
        uint Photometric = 34892,
        int[]? ColorMatrix = null,
        int[]? Reduction = null,
        bool WhiteXy = false,
        uint Orientation = 1,
        Func<int, int, int, ushort>? Pixel = null);

    /// <summary>
    /// A minimal DNG. With <paramref name="thumbnailFirst"/> it is laid out like VueScan's:
    /// IFD0 is an 8-bit RGB thumbnail (NewSubFileType 1) and the 16-bit LinearRaw image is in a SubIFD.
    /// Otherwise IFD0 is the full image and the SubIFD a thumbnail.
    /// </summary>
    private static byte[] BuildDng(bool bigEndian, bool thumbnailFirst, DngOptions? options = null, bool bigTiff = false)
    {
        options ??= new DngOptions();
        var thumbPixels = new byte[ThumbWidth * ThumbHeight * 3];
        for (var i = 0; i < thumbPixels.Length; i += 3) { thumbPixels[i] = 220; thumbPixels[i + 1] = 30; thumbPixels[i + 2] = 30; }

        var bands = options.Bands;
        var pixel = options.Pixel ?? (static (x, y, band) => band switch
        {
            0 => 8000,
            1 => (ushort)(65535 * y / (FullHeight - 1)),
            2 => (ushort)(65535 * x / (FullWidth - 1)),
            _ => 0
        });
        var fullPixels = new byte[FullWidth * FullHeight * 2 * bands];
        for (var y = 0; y < FullHeight; y++)
        {
            for (var x = 0; x < FullWidth; x++)
            {
                var at = (y * FullWidth + x) * 2 * bands;
                for (var band = 0; band < bands; band++)
                {
                    Write16(fullPixels, at + (band * 2), pixel(x, y, band), bigEndian);
                }
            }
        }

        var thumb = new ImageSpec(1, ThumbWidth, ThumbHeight, 8, 2, thumbPixels, 3);
        var full = new ImageSpec(0, FullWidth, FullHeight, 16, options.Photometric, fullPixels, bands);
        var (first, second) = thumbnailFirst ? (thumb, full) : (full, thumb);

        var writer = new TiffWriter(bigEndian, bigTiff);
        var firstData = writer.Append(first.Pixels);
        var secondData = writer.Append(second.Pixels);

        // IFD0 needs the SubIFD's offset, so lay the SubIFD out first at a known position.
        var firstEntries = ImageEntries(first, firstData, options);
        firstEntries.Add(new Entry(330, 4, [0]));
        firstEntries.Sort((a, b) => a.Tag.CompareTo(b.Tag)); // TIFF requires tags in order
        var firstIfdOffset = writer.Length;
        var secondIfdOffset = firstIfdOffset + writer.MeasureIfd(firstEntries);
        firstEntries[firstEntries.FindIndex(e => e.Tag == 330)] = new Entry(330, 4, [(uint)secondIfdOffset]);
        writer.WriteIfd(firstEntries);
        writer.WriteIfd(ImageEntries(second, secondData, dngTags: null));
        writer.SetFirstIfd(firstIfdOffset);
        return writer.ToArray();
    }

    private static List<Entry> ImageEntries(ImageSpec image, uint dataOffset, DngOptions? dngTags)
    {
        var entries = new List<Entry>
        {
            new(254, 4, [image.NewSubFileType]),
            new(256, 4, [(uint)image.Width]),
            new(257, 4, [(uint)image.Height]),
            new(258, 3, Enumerable.Repeat(image.Bits, image.Bands).ToArray()),
            new(259, 3, [1]),
            new(262, 3, [image.Photometric]),
            new(273, 4, [dataOffset]),
            new(277, 3, [(uint)image.Bands]),
            new(278, 4, [(uint)image.Height]),
            new(279, 4, [(uint)image.Pixels.Length]),
            new(284, 3, [1]),
        };
        if (image.Bits == 16)
        {
            entries.Add(new Entry(50717, 4, [65535])); // WhiteLevel
        }

        if (dngTags is not null)
        {
            entries.Add(new Entry(274, 3, [dngTags.Orientation]));
            entries.Add(new Entry(50706, 1, [1, 4, 0, 0]));       // DNGVersion
            entries.Add(new Entry(50707, 1, [1, 1, 0, 0]));       // DNGBackwardVersion
            entries.Add(new Entry(50708, 2, "Test Scanner"u8.ToArray().Select(b => (uint)b).Append(0u).ToArray())); // UniqueCameraModel
            var colorMatrix = dngTags.ColorMatrix ?? [10000, 0, 0, 0, 10000, 0, 0, 0, 10000];
            entries.Add(new Entry(50721, 10, TenThousandths(colorMatrix)));    // ColorMatrix1
            if (dngTags.Reduction is { } reduction)
            {
                entries.Add(new Entry(50725, 10, TenThousandths(reduction))); // ReductionMatrix1
            }

            if (dngTags.WhiteXy)
            {
                entries.Add(new Entry(50729, 5, [3127, 10000, 3290, 10000])); // AsShotWhiteXY (D65)
            }
            else
            {
                entries.Add(new Entry(50728, 5, [1, 1, 1, 1, 1, 1]));        // AsShotNeutral
            }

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

    private sealed record ImageSpec(uint NewSubFileType, int Width, int Height, uint Bits, uint Photometric, byte[] Pixels, int Bands);

    private static uint[] TenThousandths(int[] values) =>
        values.SelectMany(static value => new[] { unchecked((uint)value), 10000u }).ToArray();

    // Values: BYTE/ASCII one per byte, SHORT/LONG one each, RATIONAL/SRATIONAL two (numerator, denominator).
    private sealed record Entry(ushort Tag, ushort Type, uint[] Values);

    private sealed class TiffWriter
    {
        private readonly bool _bigEndian;
        private readonly bool _bigTiff;
        private readonly MemoryStream _stream = new();

        private int InlineSize => _bigTiff ? 8 : 4;
        private int HeadSize(int entries) => _bigTiff ? 8 + entries * 20 + 8 : 2 + entries * 12 + 4;

        public TiffWriter(bool bigEndian, bool bigTiff)
        {
            _bigEndian = bigEndian;
            _bigTiff = bigTiff;
            _stream.Write(bigEndian ? "MM"u8 : "II"u8);
            WriteU16((ushort)(bigTiff ? 43 : 42));
            if (bigTiff)
            {
                WriteU16(8);
                WriteU16(0);
            }

            WriteOffset(0);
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
            return HeadSize(entries.Count) + entries.Sum(e => Padded(Payload(e).Length));
        }

        public void WriteIfd(List<Entry> entries)
        {
            var ifdOffset = _stream.Length;
            var extraOffset = ifdOffset + HeadSize(entries.Count);
            var extra = new MemoryStream();
            if (_bigTiff) WriteOffset(entries.Count);
            else WriteU16((ushort)entries.Count);
            foreach (var entry in entries)
            {
                var payload = Payload(entry);
                WriteU16(entry.Tag);
                WriteU16(entry.Type);
                WriteOffset((uint)(entry.Type is 5 or 10 ? entry.Values.Length / 2 : entry.Values.Length));
                if (payload.Length <= InlineSize)
                {
                    _stream.Write(payload);
                    _stream.Write(new byte[InlineSize - payload.Length]);
                }
                else
                {
                    WriteOffset(extraOffset + extra.Length);
                    extra.Write(payload);
                    if (extra.Length % 2 != 0) extra.WriteByte(0);
                }
            }

            WriteOffset(0);
            extra.Position = 0;
            extra.CopyTo(_stream);
        }

        public void SetFirstIfd(long offset)
        {
            _stream.Position = _bigTiff ? 8 : 4;
            WriteOffset(offset);
            _stream.Position = _stream.Length;
        }

        public byte[] ToArray() => _stream.ToArray();

        private long Padded(int length) => length <= InlineSize ? 0 : length + (length % 2);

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

        private void WriteOffset(long value)
        {
            if (!_bigTiff)
            {
                WriteU32((uint)value);
                return;
            }

            Span<byte> buffer = stackalloc byte[8];
            if (_bigEndian) BinaryPrimitives.WriteInt64BigEndian(buffer, value);
            else BinaryPrimitives.WriteInt64LittleEndian(buffer, value);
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
