using System;
using System.Collections.Generic;
using FitsPhotometry.Core.Camera;
using FitsPhotometry.Core.Fits;

namespace FitsPhotometry.Core.Tests;

/// <summary>#30: ADU scale on calibrated frames, estimated from the sky noise.</summary>
public class SkyNoiseAduScaleTests
{
    private const int W = 800, H = 800;

    /// <summary>Calibrated (bias removed) sky frame in STORED units: sky skyE electrons per pixel,
    /// read noise readE, electrons per stored unit gStored. Deterministic.</summary>
    private static float[] CalibratedSky(double gStored, double skyE, double readE, int seed)
    {
        var rng = new Random(seed);
        var px = new float[W * H];
        double sigmaE = Math.Sqrt(skyE + readE * readE);
        for (int i = 0; i < px.Length; i++)
        {
            double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
            double z = Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
            px[i] = (float)((skyE + sigmaE * z) / gStored);
        }
        return px;
    }

    private static FitsHeader Header(int bitpix, double? egain, params string[] history)
    {
        var cards = new List<FitsCard> { new() { Keyword = "BITPIX", Value = bitpix.ToString() } };
        if (egain is double g) cards.Add(new() { Keyword = "EGAIN", Value = g.ToString("R") });
        foreach (var h in history) cards.Add(new() { Keyword = "HISTORY", Value = h });
        return new FitsHeader(cards);
    }

    [Theory]
    [InlineData(3.62, 16, 40.0)]     // ASI183MM gain 0, 12-bit stored x16, low sky
    [InlineData(3.62, 16, 400.0)]    // same, bright sky
    [InlineData(0.2429, 1, 300.0)]   // ASI2600 gain 100, native 16-bit
    [InlineData(1.00858, 16, 25.0)]  // ASI183MM gain 111, short exposure
    public void CalibratedFloatFrame_ScaleFromSkyNoise(double egain, int trueScale, double skyE)
    {
        var px = CalibratedSky(egain / trueScale, skyE, 2.0, seed: 11);
        var profile = new CameraProfile();
        CameraProfileResolver.ResolveAduScale(profile, Header(-32, egain), px, W, H);

        Assert.Equal(trueScale, profile.AduScale);
        Assert.StartsWith("estimated from sky noise", profile.AduScaleSource);
    }

    /// <summary>A noisy camera (8 e- read noise) under a dark sky (10 e-): the read noise dominates,
    /// so the assumed 2 e- reads the gain ~3x low and can't choose a scale, while the profile's
    /// real read noise gets it exactly.</summary>
    [Fact]
    public void ProfileReadNoise_IsUsed_AndDecidesADarkSkyFrame()
    {
        var px = CalibratedSky(3.62 / 16, 10.0, 8.0, seed: 21);

        var assumed = new CameraProfile();
        CameraProfileResolver.ResolveAduScale(assumed, Header(-32, 3.62), px, W, H);
        Assert.Null(assumed.AduScale);
        Assert.StartsWith("unverified", assumed.AduScaleSource);

        var known = new CameraProfile { ReadNoiseElectrons = 8.0 };
        CameraProfileResolver.ResolveAduScale(known, Header(-32, 3.62), px, W, H);
        Assert.Equal(16, known.AduScale);
        Assert.Contains("read noise 8 e-", known.AduScaleSource);
    }

    [Fact]
    public void AssumedReadNoise_IsNamedInTheSource()
    {
        var px = CalibratedSky(3.62 / 16, 200, 2.0, seed: 4);
        var p = new CameraProfile();
        CameraProfileResolver.ResolveAduScale(p, Header(-32, 3.62), px, W, H);
        Assert.Contains("assumed 2 e- read noise", p.AduScaleSource);
    }

    [Fact]
    public void WithoutDimensions_FallsBackToOldBehaviour()
    {
        var px = CalibratedSky(3.62 / 16, 200, 2.0, seed: 3);
        var profile = new CameraProfile();
        CameraProfileResolver.ResolveAduScale(profile, Header(-32, 3.62), px);
        Assert.Null(profile.AduScale);
        Assert.StartsWith("unverified", profile.AduScaleSource);
    }

    /// <summary>A calibrated frame saved as integers has BITPIX > 0 but no x16 pattern. Before #30
    /// it was taken as a trustworthy "scale 1"; the HISTORY line now routes it to the estimate.</summary>
    [Fact]
    public void IntegerSavedCalibratedFrame_IsNotReadAsScale1()
    {
        var px = CalibratedSky(3.62 / 16, 200, 2.0, seed: 5);
        for (int i = 0; i < px.Length; i++) px[i] = MathF.Round(px[i]);

        var raw = new CameraProfile();
        CameraProfileResolver.ResolveAduScale(raw, Header(16, 3.62), px, W, H);
        Assert.Equal(1, raw.AduScale);                     // no calibration marker: raw rule applies

        var cal = new CameraProfile();
        CameraProfileResolver.ResolveAduScale(cal, Header(16, 3.62, "Dark subtracted and flat corrected"), px, W, H);
        Assert.Equal(16, cal.AduScale);
    }

    [Fact]
    public void NormalizedFrame_GivesNoEstimate()
    {
        var px = CalibratedSky(3.62 / 16, 200, 2.0, seed: 9);
        for (int i = 0; i < px.Length; i++) px[i] /= 10000f;     // values near 0.1, like a normalized flat-fielded frame
        Assert.Null(SkyNoiseGainEstimator.EstimateGain(px, W, H));
    }
}
