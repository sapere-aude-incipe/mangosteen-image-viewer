using NetVips;
using System.IO;

namespace Mangosteen.Decoding;

/// <summary>
/// Opens files for random access through libvips. libvips caches such loads by file name only, so
/// a file overwritten under the same name would keep showing its old pixels. The cached load is
/// reused while the file is unchanged (it holds the decoded pixels that every tile needs) and
/// replaced as soon as the file's size or modification time differs.
/// </summary>
internal static class VipsFileLoader
{
    private const int MaximumTrackedFiles = 256;
    private static readonly object Gate = new();
    private static readonly Dictionary<(string Path, int SubIfd), (long Length, DateTime LastWrite)> LoadedVersions = [];

    public static Image LoadRandomAccess(string path)
    {
        return Load(path, subIfd: -1, revalidate => Image.NewFromFile(
            path,
            access: Enums.Access.Random,
            failOn: Enums.FailOn.None,
            kwargs: revalidate ? new VOption { { "revalidate", true } } : null));
    }

    public static Image LoadTiffSubImage(string path, int subIfd)
    {
        return Load(path, subIfd, revalidate => Image.Tiffload(
            path,
            subifd: subIfd,
            access: Enums.Access.Random,
            failOn: Enums.FailOn.None,
            revalidate: revalidate ? true : null));
    }

    private static Image Load(string path, int subIfd, Func<bool, Image> load)
    {
        var key = (Path.GetFullPath(path).ToUpperInvariant(), subIfd);
        lock (Gate)
        {
            // Read before loading: a write that lands during the load then looks like a new version.
            var file = new FileInfo(path);
            var version = (file.Length, file.LastWriteTimeUtc);
            if (LoadedVersions.TryGetValue(key, out var loaded) && loaded == version)
            {
                return load(false);
            }

            var image = load(true);
            // Forgetting a file only costs one extra reload, never a stale image.
            if (LoadedVersions.Count >= MaximumTrackedFiles) LoadedVersions.Clear();
            LoadedVersions[key] = version;
            return image;
        }
    }
}
