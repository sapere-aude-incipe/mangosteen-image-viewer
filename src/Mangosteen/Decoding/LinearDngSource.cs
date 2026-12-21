using NetVips;
using System.Collections.Concurrent;
using System.IO;

namespace Mangosteen.Decoding;

/// <summary>
/// Renders "linear" DNGs (already demosaiced RGB, PhotometricInterpretation LinearRaw), such as
/// VueScan's scanner DNGs, through libvips.
/// The DNG's own black/white levels, reduction matrix (which drops an infrared plane),
/// colour matrix, as-shot white and baseline exposure are applied, then the result is encoded
/// as 16-bit sRGB. No automatic brightening is done: the picture looks as the DNG stores it.
/// Both the decoder (first view) and the GPU tile renderer open files through here, so they
/// show the same colours.
/// </summary>
internal static class LinearDngSource
{
    private const int LinearRawPhotometric = 34892;

    // Linear sRGB (D65) from CIE XYZ.
    private static readonly double[,] XyzToLinearSrgb =
    {
        { 3.2404542, -1.5371385, -0.4985314 },
        { -0.9692660, 1.8760108, 0.0415560 },
        { 0.0556434, -0.2040259, 1.0572252 }
    };

    private static readonly double[] D65Xyz = [0.95047, 1.0, 1.08883];

    private const int MaximumCachedRecipes = 256;
    private static readonly ConcurrentDictionary<(string Path, long Length, DateTime LastWrite), Recipe?> Cache = new();

    /// <summary>The display-ready image for a supported linear DNG, otherwise null.</summary>
    public static Image? TryOpen(string path)
    {
        if (TryGetRecipe(path) is not { } recipe)
        {
            return null;
        }

        using var raw = VipsFileLoader.LoadTiffSubImage(path, recipe.SubIfdIndex);
        if (raw.Bands != recipe.InputBands || raw.Width != recipe.Width || raw.Height != recipe.Height)
        {
            return null;
        }

        using var asFloat = raw.Cast(Enums.BandFormat.Float);
        using var normalized = asFloat.Linear(recipe.Scale, recipe.Offset);
        using var matrix = Image.NewFromArray(recipe.Matrix);
        using var combined = normalized.Recomb(matrix);
        using var clamped = combined.Clamp(0, 1);
        using var scRgb = clamped.Copy(interpretation: Enums.Interpretation.Scrgb);
        var srgb = scRgb.Colourspace(Enums.Interpretation.Rgb16);
        if (recipe.Orientation is > 1 and <= 8)
        {
            // The orientation tag is in the first IFD, which the sub-image load does not see.
            var oriented = srgb.Mutate(image => image.Set("orientation", recipe.Orientation));
            srgb.Dispose();
            return oriented;
        }

        return srgb;
    }

    public static bool CanOpen(string path) => TryGetRecipe(path) is not null;

    /// <summary>Opens <paramref name="path"/> through the DNG path when it applies, otherwise with libvips' own loader.</summary>
    public static Image OpenOrLoad(string path, Enums.Access access)
    {
        return TryOpen(path) ??
            (access == Enums.Access.Random
                ? VipsFileLoader.LoadRandomAccess(path)
                : Image.NewFromFile(path, access: access, failOn: Enums.FailOn.None));
    }

    private static Recipe? TryGetRecipe(string path)
    {
        if (!string.Equals(ImageFileExtensions.NormalizeExtension(path), ".dng", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        FileInfo file;
        try
        {
            file = new FileInfo(path);
            if (!file.Exists) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        try
        {
            var key = (Path.GetFullPath(path), file.Length, file.LastWriteTimeUtc);
            if (Cache.TryGetValue(key, out var cached)) return cached;

            var recipe = RawSubImageProbe.Read(path) is { } layout ? CreateRecipe(layout) : null;
            if (Cache.Count >= MaximumCachedRecipes) Cache.Clear();
            Cache[key] = recipe;
            return recipe;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The scanner may still be writing the file. That says nothing about its layout, so do
            // not remember it: the next attempt must look again.
            return null;
        }
    }

    internal static Recipe? CreateRecipe(RawSubImageProbe.SubImageLayout layout)
    {
        var main = layout.Main;
        var bands = main.SamplesPerPixel;
        if (main.Photometric != LinearRawPhotometric ||
            main.SampleFormat != 1 ||
            main.PlanarConfiguration != 1 ||
            main.BitsPerSample is not (8 or 16) ||
            main.Compression is not (1 or 5 or 8 or 32946) || // none, LZW, Deflate: libtiff decodes these
            main.HasLinearizationTable ||
            main.HasBlackLevelDeltas ||
            bands is < 3 or > 4)
        {
            return null;
        }

        // Reduction matrix: 3 x bands, mapping the stored planes to three colour planes.
        double[,] reduction;
        if (layout.ReductionMatrix1.Length == 3 * bands)
        {
            reduction = ToMatrix(layout.ReductionMatrix1, 3, bands);
        }
        else if (bands == 3)
        {
            reduction = Identity(3);
        }
        else
        {
            return null; // a fourth plane without instructions on how to reduce it
        }

        // ColorMatrix1 maps XYZ to the stored planes (bands x 3); reduce it to 3 x 3.
        double[,] xyzToCamera;
        if (layout.ColorMatrix1.Length == 3 * bands)
        {
            xyzToCamera = Multiply(reduction, ToMatrix(layout.ColorMatrix1, bands, 3));
        }
        else if (layout.ColorMatrix1.Length == 9)
        {
            xyzToCamera = ToMatrix(layout.ColorMatrix1, 3, 3);
        }
        else
        {
            return null;
        }

        if (Invert(xyzToCamera) is not { } cameraToXyz)
        {
            return null;
        }

        var cameraToSrgb = Multiply(XyzToLinearSrgb, cameraToXyz);

        // White balance: the as-shot neutral (camera values of a neutral grey) becomes neutral grey.
        double[]? neutral = null;
        if (layout.AsShotNeutral.Length == bands)
        {
            neutral = Multiply(reduction, layout.AsShotNeutral);
        }
        else if (layout.AsShotNeutral.Length == 3)
        {
            neutral = layout.AsShotNeutral;
        }
        else if (layout.AsShotWhiteXy is [var x, var y] && y > 0)
        {
            neutral = Multiply(xyzToCamera, [x / y, 1, (1 - x - y) / y]);
        }

        neutral ??= Multiply(xyzToCamera, D65Xyz);
        var neutralSrgb = Multiply(cameraToSrgb, neutral);
        var luminance = (0.2126 * neutralSrgb[0]) + (0.7152 * neutralSrgb[1]) + (0.0722 * neutralSrgb[2]);
        if (neutralSrgb.Any(static value => value <= 0 || double.IsNaN(value)) || luminance <= 0)
        {
            return null;
        }

        var exposure = Math.Pow(2, Math.Clamp(layout.BaselineExposure, -8, 8));
        var whiteBalanced = new double[3, 3];
        for (var row = 0; row < 3; row++)
        {
            var gain = luminance / neutralSrgb[row] * exposure;
            for (var column = 0; column < 3; column++)
            {
                whiteBalanced[row, column] = cameraToSrgb[row, column] * gain;
            }
        }

        // One recomb from the stored planes straight to linear sRGB.
        var combined = Multiply(whiteBalanced, reduction);

        var maximum = (1 << main.BitsPerSample) - 1;
        var scale = new double[bands];
        var offset = new double[bands];
        for (var band = 0; band < bands; band++)
        {
            var black = PerBand(main.BlackLevel, band, 0);
            var white = PerBand(main.WhiteLevel, band, maximum);
            if (white <= black)
            {
                return null;
            }

            scale[band] = 1 / (white - black);
            offset[band] = -black / (white - black);
        }

        return new Recipe(layout.SubIfdIndex, main.Width, main.Height, bands, scale, offset, combined, layout.Orientation);
    }

    internal sealed record Recipe(
        int SubIfdIndex,
        int Width,
        int Height,
        int InputBands,
        double[] Scale,
        double[] Offset,
        double[,] Matrix,
        int Orientation);

    private static double PerBand(double[] values, int band, double fallback)
    {
        if (values.Length == 0) return fallback;
        // BlackLevel may repeat over a pattern; for linear images it is one value per sample or one in total.
        return values.Length > band ? values[band] : values[0];
    }

    private static double[,] ToMatrix(double[] values, int rows, int columns)
    {
        var matrix = new double[rows, columns];
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                matrix[row, column] = values[(row * columns) + column];
            }
        }

        return matrix;
    }

    private static double[,] Identity(int size)
    {
        var matrix = new double[size, size];
        for (var i = 0; i < size; i++) matrix[i, i] = 1;
        return matrix;
    }

    private static double[,] Multiply(double[,] left, double[,] right)
    {
        var rows = left.GetLength(0);
        var inner = left.GetLength(1);
        var columns = right.GetLength(1);
        var result = new double[rows, columns];
        for (var row = 0; row < rows; row++)
        {
            for (var column = 0; column < columns; column++)
            {
                double sum = 0;
                for (var k = 0; k < inner; k++) sum += left[row, k] * right[k, column];
                result[row, column] = sum;
            }
        }

        return result;
    }

    private static double[] Multiply(double[,] matrix, double[] vector)
    {
        var rows = matrix.GetLength(0);
        var result = new double[rows];
        for (var row = 0; row < rows; row++)
        {
            double sum = 0;
            for (var k = 0; k < vector.Length; k++) sum += matrix[row, k] * vector[k];
            result[row] = sum;
        }

        return result;
    }

    private static double[,]? Invert(double[,] m)
    {
        var a = m[0, 0]; var b = m[0, 1]; var c = m[0, 2];
        var d = m[1, 0]; var e = m[1, 1]; var f = m[1, 2];
        var g = m[2, 0]; var h = m[2, 1]; var i = m[2, 2];
        var determinant = (a * ((e * i) - (f * h))) - (b * ((d * i) - (f * g))) + (c * ((d * h) - (e * g)));
        if (Math.Abs(determinant) < 1e-12)
        {
            return null;
        }

        var inv = 1 / determinant;
        return new[,]
        {
            { ((e * i) - (f * h)) * inv, ((c * h) - (b * i)) * inv, ((b * f) - (c * e)) * inv },
            { ((f * g) - (d * i)) * inv, ((a * i) - (c * g)) * inv, ((c * d) - (a * f)) * inv },
            { ((d * h) - (e * g)) * inv, ((b * g) - (a * h)) * inv, ((a * e) - (b * d)) * inv }
        };
    }
}
