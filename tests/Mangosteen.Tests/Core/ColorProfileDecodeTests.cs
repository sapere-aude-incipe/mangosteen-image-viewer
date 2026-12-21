using ImageMagick;
using Mangosteen.Core;
using Mangosteen.Decoding;
using SkiaSharp;
using System.IO;

namespace Mangosteen.Tests.Core;

[TestClass]
public sealed class ColorProfileDecodeTests
{
    // The viewer paints pixels as sRGB, so a photo in another colour profile must be converted.
    [TestMethod]
    [DataRow("jpg")]
    [DataRow("png")]
    [DataRow("webp")]
    [DataRow("tif")]
    [DataRow("jxl")]
    [DataRow("psd")]
    public async Task AdobeRgbImageShowsItsTrueColour(string extension)
    {
        await AssertColourAsync(extension, image =>
        {
            image.SetProfile(ColorProfiles.SRGB);
            Assert.IsTrue(image.TransformColorSpace(ColorProfiles.SRGB, ColorProfiles.AdobeRGB1998));
        });
    }

    [TestMethod]
    [DataRow("jpg")]
    [DataRow("png")]
    [DataRow("webp")]
    [DataRow("jxl")]
    [DataRow("psd")]
    public async Task SrgbAndUntaggedImagesKeepTheirNumbers(string extension)
    {
        await AssertColourAsync(extension, static _ => { });
        await AssertColourAsync(extension, static image => image.SetProfile(ColorProfiles.SRGB));
    }

    private static async Task AssertColourAsync(string extension, Action<MagickImage> prepare)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mangosteen-profile-{Guid.NewGuid():N}.{extension}");
        try
        {
            using (var image = new MagickImage(MagickColor.FromRgb(200, 60, 40), 600, 400) { Quality = 100 })
            {
                prepare(image);
                image.Write(path);
            }

            using var registry = DecoderRegistry.CreateDefault();
            foreach (var full in new[] { false, true })
            {
                using var decoded = await registry.DecodeAsync(
                    new ImageDecodeRequest(path, new PixelSize(300, 200), FullResolution: full),
                    CancellationToken.None);
                using var bitmap = SKBitmap.FromImage(decoded.Frames[0].Image);
                var pixel = bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
                var context = $"{extension}, full {full}, {decoded.Metadata.DecoderName}: {pixel}";
                Assert.AreEqual(200, pixel.Red, 4, context);
                Assert.AreEqual(60, pixel.Green, 4, context);
                Assert.AreEqual(40, pixel.Blue, 4, context);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }
}
