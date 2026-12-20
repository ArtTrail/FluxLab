using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using FitsPhotometry.Core.Fits;

namespace FitsPhotometry.Core.Tests;

/// <summary>
/// #33: every supported tile-compressed (.fz) type must decode to exactly the pixels astropy gives.
/// Fixtures in Data/fz are 61x40 crops of real frames (an ASI183MM raw and a calibrated TOI-7715
/// frame) written by astropy 6.1.7, shared with TOI Factory; *.expected.f32 is astropy's own
/// decode (big-endian float32).
/// </summary>
public class CompressedImageTests
{
    private static string Fx(string name) => Path.Combine(AppContext.BaseDirectory, "Data", "fz", name);

    private static float[] Expected(string stem)
    {
        var b = File.ReadAllBytes(Fx(stem + ".expected.f32"));
        var v = new float[b.Length / 4];
        for (int i = 0; i < v.Length; i++) v[i] = BinaryPrimitives.ReadSingleBigEndian(b.AsSpan(i * 4, 4));
        return v;
    }

    [Theory]
    [InlineData("int16_rice1")]
    [InlineData("int16_gzip1")]
    [InlineData("int16_gzip2")]                      // 16x25 tiles: partial tiles at the edges
    [InlineData("int32_gzip2")]
    [InlineData("float_rice1_dither1")]
    [InlineData("float_rice1_dither2_zeros")]        // DITHER_2 exact-zero marker
    [InlineData("float_rice1_nodither")]
    [InlineData("float_gzip1_dither1")]              // VariLab #125: GZIP floats used to decode as zeros
    [InlineData("float_gzip2_dither2")]
    [InlineData("float_gzip2_lossless")]
    [InlineData("double_gzip1_lossless")]
    [InlineData("float_gzip1_nodither")]
    [InlineData("float_gzip2_nodither")]
    [InlineData("float_rice1_dither2_nan")]          // ZBLANK -> NaN
    [InlineData("float_gzip2_dither1_nan")]
    [InlineData("float_rice1_dither1_fallback")]     // GZIP_COMPRESSED_DATA fallback tile
    [InlineData("float_gzip2_dither2_fallback")]
    public void Decodes_PixelForPixel_LikeAstropy(string stem)
    {
        var img = FitsImage.Load(Fx(stem + ".fits.fz"));
        var exp = Expected(stem);
        Assert.Equal(61, img.Width);
        Assert.Equal(40, img.Height);
        Assert.Equal(exp.Length, img.Pixels.Length);
        Assert.Equal(exp.Count(float.IsNaN), img.Pixels.Count(float.IsNaN));
        for (int i = 0; i < exp.Length; i++)
            if (!(exp[i] == img.Pixels[i] || (float.IsNaN(exp[i]) && float.IsNaN(img.Pixels[i]))))
                Assert.Fail($"pixel {i % 61},{i / 61}: expected {exp[i]}, got {img.Pixels[i]}");
    }

    [Fact]
    public void Uncompressed_Copy_Matches()
    {
        Assert.Equal(Expected("int16_plain"), FitsImage.Load(Fx("int16_plain.fits")).Pixels);
        Assert.Equal(Expected("int16_rice1"), FitsImage.Load(Fx("int16_plain.fits")).Pixels);
    }

    [Theory]
    [InlineData("hcompress", "HCOMPRESS compression is not supported")]
    [InlineData("plio", "PLIO compression is not supported")]
    public void Unsupported_Types_SayWhy(string stem, string message)
    {
        var ex = Assert.Throws<NotSupportedException>(() => FitsImage.Load(Fx(stem + ".fits.fz")));
        Assert.StartsWith(message, ex.Message);
    }
}
