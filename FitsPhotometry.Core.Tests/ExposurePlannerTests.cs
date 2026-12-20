using FitsPhotometry.Core.Meter;
using Xunit;

namespace FitsPhotometry.Core.Tests;

public class ExposurePlannerTests
{
    // Full well ~ ASI183 at high gain (ADC-limited); sky-inclusive peaks expressed as a fraction.
    private const double FW = 4131.0;

    [Fact]
    public void Margin_ElevatedCase_RecommendsShorterExposure()
    {
        // Start at 51% full well, margin 1.5x, aim <=70% at best seeing.
        double peak = 0.51 * FW, sky = 30;
        var r = ExposurePlanner.Compute(peak, sky, null, FW, 20.0,
            PlannerMode.Margin, margin: 1.5, bestSeeingArcsec: 0, pixelScaleArcsec: null,
            safeFraction: 0.70);

        Assert.True(r.Available);
        Assert.Equal(1.5, r.AppliedMargin, 3);
        // peakAtBest = 30 + (0.51*4131 - 30)*1.5 = 3145.5 -> 76.1% of FW
        Assert.Equal(76.1, r.PeakPctAtBest!.Value, 1);
        // recommended = 20 * (0.7*4131) / 3145.5 = 18.39s
        Assert.Equal(18.4, r.RecommendedSeconds!.Value, 1);
        Assert.Equal(PlannerRisk.Moderate, r.Risk);
    }

    [Fact]
    public void Margin_AlreadySafe_RecommendsAtLeastCurrent_AndFlagsLow()
    {
        double peak = 0.30 * FW, sky = 30;
        var r = ExposurePlanner.Compute(peak, sky, null, FW, 20.0,
            PlannerMode.Margin, 1.5, 0, null, 0.70);

        Assert.True(r.Available);
        Assert.Equal(PlannerRisk.Low, r.Risk);
        Assert.True(r.RecommendedSeconds!.Value >= 20.0, "already-safe frame should not demand a cut");
        Assert.Contains("safe to leave", r.Headline);
    }

    [Fact]
    public void BestSeeing_DerivesFwhmFromFluxAndPeak()
    {
        // Construct so the effective FWHM comes out to 8 px: fwhm0 = sqrt(0.882542 * flux / signal).
        double signal = 2000, sky = 30, peak = sky + signal;
        double flux = 8.0 * 8.0 / 0.882542 * signal;      // -> fwhm0 = 8 px
        // best seeing 4.5" at 0.75"/px -> 6 px -> margin (8/6)^2 = 1.778
        var r = ExposurePlanner.Compute(peak, sky, flux, FW, 20.0,
            PlannerMode.BestSeeing, margin: 0, bestSeeingArcsec: 4.5, pixelScaleArcsec: 0.75,
            safeFraction: 0.70);

        Assert.True(r.Available);
        Assert.Equal(1.778, r.AppliedMargin, 2);
        // peakAtBest = 30 + 2000*1.778 = 3586 -> 86.8%
        Assert.Equal(86.8, r.PeakPctAtBest!.Value, 1);
        Assert.Equal(PlannerRisk.Moderate, r.Risk);
    }

    [Fact]
    public void BestSeeing_NeverBelowUnity_WhenSiteSeeingWorseThanCurrent()
    {
        // best seeing (10 px) worse than current (~8 px) -> no tightening expected, margin clamps to 1.
        double signal = 2000, sky = 30, peak = sky + signal;
        double flux = 8.0 * 8.0 / 0.882542 * signal;
        var r = ExposurePlanner.Compute(peak, sky, flux, FW, 20.0,
            PlannerMode.BestSeeing, 0, bestSeeingArcsec: 10.0, pixelScaleArcsec: 1.0, safeFraction: 0.70);

        Assert.True(r.Available);
        Assert.Equal(1.0, r.AppliedMargin, 3);
    }

    [Fact]
    public void BestSeeing_WhenFrameAlreadyTighter_ExplainsWhyKnobIsInert()
    {
        // Reproduces the reported case: current frame ~4.9 px, best-seeing entries (here 2" and 5" at
        // 0.258"/px = 7.8 px and 19.4 px) are both looser than the frame, so both clamp to margin 1.0
        // and give the SAME recommendation. The detail must now say why, not silently repeat a number.
        double signal = 2000, sky = 30, peak = sky + signal;
        double flux = 4.9 * 4.9 / 0.882542 * signal;      // -> fwhm0 ~ 4.9 px

        var at2 = ExposurePlanner.Compute(peak, sky, flux, FW, 12.0,
            PlannerMode.BestSeeing, 0, bestSeeingArcsec: 2.0, pixelScaleArcsec: 0.258, safeFraction: 0.70);
        var at5 = ExposurePlanner.Compute(peak, sky, flux, FW, 12.0,
            PlannerMode.BestSeeing, 0, bestSeeingArcsec: 5.0, pixelScaleArcsec: 0.258, safeFraction: 0.70);

        Assert.Equal(1.0, at2.AppliedMargin, 3);
        Assert.Equal(1.0, at5.AppliedMargin, 3);
        // Same recommendation at both settings -- that's the clamp, and it must be explained.
        Assert.Equal(at5.RecommendedSeconds!.Value, at2.RecommendedSeconds!.Value, 3);
        Assert.Contains("already tighter", at2.Detail);
        Assert.Contains("won't move this", at2.Detail);
    }

    [Fact]
    public void Unavailable_WhenNoGainOrFullWell()
    {
        Assert.False(ExposurePlanner.Compute(null, null, null, null, 20.0,
            PlannerMode.Margin, 1.5, 0, null, 0.70).Available);
    }

    [Fact]
    public void Unavailable_WhenNoExptime()
    {
        Assert.False(ExposurePlanner.Compute(2000, 30, null, FW, null,
            PlannerMode.Margin, 1.5, 0, null, 0.70).Available);
    }

    [Fact]
    public void Unavailable_BestSeeing_WithoutPlateScale()
    {
        Assert.False(ExposurePlanner.Compute(2000, 30, 100000, FW, 20.0,
            PlannerMode.BestSeeing, 0, 2.0, pixelScaleArcsec: null, safeFraction: 0.70).Available);
    }
}
