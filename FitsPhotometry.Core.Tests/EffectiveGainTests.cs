using System;
using FitsPhotometry.Core.Camera;
using FitsPhotometry.Core.Photometry;

namespace FitsPhotometry.Core.Tests;

/// <summary>
/// #29 / #31: the aperture-radius search multiplies STORED pixel values by a gain, so it must use
/// electrons per stored unit (EGAIN / ADU scale), not the header EGAIN, which is per real ADC count.
/// </summary>
public class EffectiveGainTests
{
    private const int Size = 120;

    [Fact]
    public void EffectiveGain_IsEgainDividedByAduScale()
    {
        var p = new CameraProfile { GainEPerAdu = 3.62, AduScale = 16 };
        Assert.Equal(0.22625, p.EffectiveGainEPerStoredUnit!.Value, 6);

        Assert.Equal(0.2429, new CameraProfile { GainEPerAdu = 0.2429, AduScale = 1 }.EffectiveGainEPerStoredUnit!.Value, 6);
        Assert.Equal(3.62, new CameraProfile { GainEPerAdu = 3.62 }.EffectiveGainEPerStoredUnit!.Value, 6);   // no scale -> 1
        Assert.Null(new CameraProfile { AduScale = 16 }.EffectiveGainEPerStoredUnit);
    }

    /// <summary>A faint Gaussian star on sky, built in real 12-bit ADC counts, then stored x16 the
    /// way NINA writes an ASI183MM frame. With the effective gain the stored frame must give the
    /// same radius as the native-count frame does with EGAIN; with raw EGAIN it must not.</summary>
    [Fact]
    public void RadiusOnX16StoredFrame_WithEffectiveGain_MatchesNativeCounts()
    {
        const double egain = 3.62;
        var native = MakeStarFrame(seed: 7);
        var stored = new float[native.Length];
        for (int i = 0; i < native.Length; i++) stored[i] = native[i] * 16f;

        var profile = new CameraProfile { GainEPerAdu = egain, AduScale = 16 };

        var rNative = StarCentroid.TryCentroid(native, Size, Size, 60, 60, egain);
        var rStored = StarCentroid.TryCentroid(stored, Size, Size, 60, 60, profile.EffectiveGainEPerStoredUnit);
        var rRawEgain = StarCentroid.TryCentroid(stored, Size, Size, 60, 60, egain);

        Assert.NotNull(rNative); Assert.NotNull(rStored); Assert.NotNull(rRawEgain);
        Assert.Equal(rNative!.Value.Radius, rStored!.Value.Radius, 6);
        Assert.Equal(rNative.Value.CenterX, rStored.Value.CenterX, 6);
        // The bug: raw EGAIN on stored values overstates electrons 16x and shrinks the aperture.
        Assert.True(rRawEgain!.Value.Radius < rStored.Value.Radius,
            $"raw-EGAIN radius {rRawEgain.Value.Radius} should be smaller than {rStored.Value.Radius}");
    }

    /// <summary>Sky 200 counts, Gaussian noise ~6 counts, star sigma 3 px with 6000 counts total, in
    /// integer ADC counts. Deterministic (seeded).</summary>
    private static float[] MakeStarFrame(int seed)
    {
        var rng = new Random(seed);
        var px = new float[Size * Size];
        const double sky = 200, noise = 6, sigma = 3.0, total = 6000;
        double norm = total / (2 * Math.PI * sigma * sigma);
        for (int y = 0; y < Size; y++)
            for (int x = 0; x < Size; x++)
            {
                double dx = x - 60.3, dy = y - 59.8;
                double star = norm * Math.Exp(-(dx * dx + dy * dy) / (2 * sigma * sigma));
                double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
                double g = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
                px[y * Size + x] = (float)Math.Round(sky + star + noise * g);
            }
        return px;
    }
}
