using ImageMagick;
using Mangosteen.Rendering.Advanced;
using System.IO;

namespace Mangosteen.Tests.Core;

[TestClass]
public sealed class LargeImageTileFreshnessTests
{
    [TestMethod]
    public async Task TilesFollowATiffOverwrittenUnderTheSameName()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mangosteen-tiles-{Guid.NewGuid():N}.tif");
        try
        {
            var source = new VipsLargeImageSource();
            var minute = 0;
            foreach (var (color, expected) in new[] { (MagickColors.Red, 0), (MagickColors.Lime, 1), (MagickColors.Blue, 2) })
            {
                using (var image = new MagickImage(color, 1400, 1400)) image.Write(path);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(++minute));
                var pyramid = new ImagePyramid(1400, 1400);

                // Full resolution twice (the second reuses the cached load), then the reduced level.
                foreach (var level in new[] { 0, 0, 1 })
                {
                    var tile = await source.DecodeTileAsync(path, pyramid, new ImageTileKey(level, 0, 0), CancellationToken.None);
                    var bytes = tile.PixelFormat == ImageTilePixelFormat.Rgba16 ? 2 : 1;
                    for (var channel = 0; channel < 3; channel++)
                    {
                        Assert.AreEqual(channel == expected ? 255 : 0, tile.Pixels[channel * bytes], $"{color}, level {level}, channel {channel}");
                    }
                }
            }

            source.ReleaseCachedData();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void EvictionKeepsTheCurrentViewAndDropsTheOldestOthers()
    {
        var tiles = Enumerable.Range(0, 6).Select(x => (Key: new ImageTileKey(0, x, 0), Bytes: 10L, LastUse: (long)x)).ToArray();
        var wanted = tiles[..2].Select(static tile => tile.Key).ToHashSet();

        CollectionAssert.AreEqual(
            new[] { tiles[2].Key, tiles[3].Key },
            GpuLargeImageRenderer.SelectEvictions(tiles, wanted, budgetBytes: 40));
        // A view that alone exceeds the budget stays loaded instead of being requested over and over.
        Assert.IsEmpty(GpuLargeImageRenderer.SelectEvictions(tiles[..2], wanted, budgetBytes: 5));
        Assert.IsEmpty(GpuLargeImageRenderer.SelectEvictions(tiles, wanted, budgetBytes: 60));
    }
}
