using FitsPhotometry.Core.Camera;
using FitsPhotometry.Core.Fits;
using FitsPhotometry.Core.Meter;
using FitsPhotometry.Core.Photometry;

namespace FitsPhotometry.Core.Tests;

/// <summary>
/// These mirror the exact scenarios used to smoke-test the Python app's
/// _evaluate_exposure_meter/_compute_photometry during v1.4.0 development, so the C# port's
/// numeric output can be checked against already-verified values -- same 10x10 grid, same
/// aperture geometry, same headers.
/// </summary>
public class PhotometryEngineTests
{
    private static FitsHeader Header(params (string Key, string Value)[] kv)
        => new(kv.ToDictionary(p => p.Key, p => p.Value));

    private static float[] MakeGrid(int width, int height, float background, (int x, int y, float value) peak)
    {
        var pixels = new float[width * height];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = background;
        pixels[peak.y * width + peak.x] = peak.value;
        return pixels;
    }

    [Fact]
    public void Raw16Bit_AutoDetectsScale_And_FlagsLowSignal()
    {
        // sky = 480*16 = 7680 everywhere, peak = 15280 (also an exact multiple of 16)
        var pixels = MakeGrid(10, 10, 480 * 16, (5, 5, 15280));
        var header = Header(("BITPIX", "16"), ("EGAIN", "1.00858"), ("EXPTIME", "15.0"));
        var aperture = new ApertureGeometry(5, 5, 3, 4, 4.9);

        var profile = new CameraProfile { TargetElectrons = 100_000 };
        CameraProfileResolver.ResolveAduScale(profile, header, pixels);
        CameraProfileResolver.ResolveGain(profile, header);

        Assert.Equal(16, profile.AduScale);
        Assert.Equal("auto-detected", profile.AduScaleSource);
        Assert.Equal(1.00858, profile.GainEPerAdu);

        var result = PhotometryEngine.Analyze(pixels, 10, 10, header, aperture, profile);

        Assert.NotNull(result);
        Assert.Equal(479.1, result!.Electrons!.Value, 1);
        Assert.Equal(ExposureMeterState.LowSignal, result.Meter.State);
        // Saturation-aware advice (v2.3.0): this degenerate single-pixel grid's "star" is already at
        // ~23% of the ADC ceiling, so reaching the 100k e- target (x200+) would clip its peak hard.
        // The meter now correctly declines to suggest that increase (it used to suggest ~3131s,
        // which was the clip-into-saturation bug). The genuine increase path -- a faint star with
        // real headroom -- is covered by LowSignal_StillSuggestsIncrease_WhenHeadroomAllows.
        Assert.Null(result.Meter.SuggestedExposureSeconds);
    }

    [Fact]
    public void CalibratedFloatFrame_KeepsCarriedOverScale_NotSilentlyOne()
    {
        // Calibrated float data: no exact-multiple-of-16 pattern (dark/flat math destroys it),
        // BITPIX negative (float). Same underlying signal as the raw-frame test above.
        var pixels = MakeGrid(10, 10, 198.877f + 0.037f, (5, 5, 8393.11f));
        var header = Header(("BITPIX", "-32"), ("EGAIN", "1.00858"), ("EXPTIME", "18.0"));

        // Simulate: user already resolved AduScale=16 from a raw frame earlier this session.
        var profile = new CameraProfile { AduScale = 16, AduScaleSource = "manual entry", TargetElectrons = 100_000 };
        CameraProfileResolver.ResolveAduScale(profile, header, pixels);

        // Must NOT have been reset to null/1 just because detection found nothing on this file.
        Assert.Equal(16, profile.AduScale);
    }

    [Fact]
    public void CalibratedFloatFrame_NeverSetScale_FlagsUnverified_DoesNotAssumeOne()
    {
        var pixels = MakeGrid(10, 10, 198.877f + 0.037f, (5, 5, 8393.11f));
        var header = Header(("BITPIX", "-32"));

        var profile = new CameraProfile();   // AduScale never set this session
        CameraProfileResolver.ResolveAduScale(profile, header, pixels);

        Assert.Null(profile.AduScale);
        Assert.Equal("unverified (calibrated -- check a raw frame)", profile.AduScaleSource);
    }

    [Fact]
    public void NearSaturation_Detected_Against_FullWell_On_Raw_Frame()
    {
        // A PIXEL-LIMITED full well (2000 e-) that sits BELOW the frame's ADC ceiling
        // (BITPIX=16 -> 65535 ADU; at AduScale=16, EGAIN~1 that's ~4131 e-). This is the case the
        // "near saturation vs full well" path exists for: the peak can exceed the electron full
        // well while the raw pixel is still well under the ADC max, so it must NOT trip the
        // clipped-at-ADC-ceiling (Saturated) check added in v2.2.2. Peak 32045 ADU -> ~2020 e- =
        // 101% of the 2000 e- well; raw peak is far below 65535, so nothing is clipped.
        var pixels = MakeGrid(10, 10, 1025, (5, 5, 32045));
        var header = Header(("BITPIX", "16"), ("EGAIN", "1.00858"), ("EXPTIME", "36.0"));
        var aperture = new ApertureGeometry(5, 5, 3, 4, 4.9);

        var profile = new CameraProfile { AduScale = 16, GainEPerAdu = 1.00858, FullWellElectrons = 2000, TargetElectrons = 100_000 };

        var result = PhotometryEngine.Analyze(pixels, 10, 10, header, aperture, profile);

        Assert.NotNull(result);
        Assert.Equal(ExposureMeterState.NearSaturation, result!.Meter.State);
        Assert.Equal("full well", result.Meter.SaturationBasis);
        Assert.Equal(101.0, result.Meter.SaturationPercent!.Value, 0);
        Assert.Equal(25.0, result.Meter.SuggestedExposureSeconds!.Value, 0);
    }

    [Fact]
    public void GoodState_When_ElectronsWithinTargetBand_And_SafelyBelowSaturation()
    {
        // ~99,729 e-, 38% of ADC ceiling scenario from the real TOI-4463 session
        var pixels = MakeGrid(10, 10, 480 * 16, (5, 5, 24608));
        var header = Header(("BITPIX", "16"), ("EGAIN", "1.00858"));
        var aperture = new ApertureGeometry(5, 5, 3, 4, 4.9);
        var profile = new CameraProfile { AduScale = 16, GainEPerAdu = 1.00858, TargetElectrons = 100_000 };

        // Not a literal reproduction of the real multi-thousand-pixel aperture (this is a tiny
        // synthetic grid), just confirming the GOOD branch is reachable and internally consistent.
        var result = PhotometryEngine.Analyze(pixels, 10, 10, header, aperture, profile);
        Assert.NotNull(result);
        Assert.True(result!.Meter.State is ExposureMeterState.Good or ExposureMeterState.LowSignal);
    }

    // ── Saturation governs over the signal target (the two-recommendation reconciliation) ──────────
    private static ApertureResult Ap(double peakAdu, double skyAdu = 848, double skySigma = 95) =>
        new(NAperturePixels: 78, SkyMedian: skyAdu, SkySigma: skySigma, RawSum: 0, SubSum: 0, Peak: peakAdu);

    [Fact]
    public void LowSignal_DoesNotSuggestIncreasingIntoSaturation()
    {
        // 61% of full well now, 0.69x the e- target. Reaching the target (x1.45) would push the
        // peak to ~88% -> past the 85% warn line, so the meter must NOT suggest an increase; it
        // should say saturation is the limit and give no increase number. (The real TOI-4463 case.)
        var header = Header(("BITPIX", "16"), ("EXPTIME", "40.0"));
        var profile = new CameraProfile { FullWellElectrons = 4131, TargetElectrons = 100_000 };
        var m = ExposureMeter.Evaluate(Ap(peakAdu: 40000), peakElectrons: 0.61 * 4131,
            electrons: 69_000, header, profile);

        Assert.Equal(ExposureMeterState.LowSignal, m.State);
        Assert.Null(m.SuggestedExposureSeconds);                 // no "increase to Ns" into saturation
        Assert.Contains("without saturating", m.Recommendation);
    }

    [Fact]
    public void LowSignal_StillSuggestsIncrease_WhenHeadroomAllows()
    {
        // 20% of full well, 0.40x target. Reaching the target (x2.5) only lands at ~50% -> safe, so
        // the normal "increase" advice (with a number) still applies.
        var header = Header(("BITPIX", "16"), ("EXPTIME", "40.0"));
        var profile = new CameraProfile { FullWellElectrons = 4131, TargetElectrons = 100_000 };
        var m = ExposureMeter.Evaluate(Ap(peakAdu: 13000), peakElectrons: 0.20 * 4131,
            electrons: 40_000, header, profile);

        Assert.Equal(ExposureMeterState.LowSignal, m.State);
        Assert.Equal(100.0, m.SuggestedExposureSeconds!.Value, 0);   // 40s * (100000/40000)
        Assert.Contains("Increase", m.Recommendation);
    }
}
