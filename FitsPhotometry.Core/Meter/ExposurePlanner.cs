using System;

namespace FitsPhotometry.Core.Meter;

/// <summary>How the planner derives the peak-concentration headroom.</summary>
public enum PlannerMode
{
    /// <summary>User states the rise factor directly ("peak may climb up to Nx"). Needs no site
    /// characterization, so it is the default.</summary>
    Margin,

    /// <summary>Derived from the site's best-case seeing (arcsec) vs the measured frame's effective
    /// FWHM. More accurate once the site is characterized, but needs a plate scale.</summary>
    BestSeeing,
}

/// <summary>Qualitative set-and-forget risk at the CURRENT exposure.</summary>
public enum PlannerRisk { Low, Moderate, High, Unknown }

/// <summary>Result of an exposure-planning calculation. <see cref="Available"/> is false when the
/// inputs needed (gain/full well, or a plate scale in BestSeeing mode) are missing.</summary>
public sealed record PlannerResult(
    bool Available,
    double? RecommendedSeconds,
    double? PeakPctAtBest,
    double AppliedMargin,
    PlannerRisk Risk,
    string Headline,
    string Detail);

/// <summary>
/// "Plan the night, set once" exposure advisor (v2.3.0). Unlike the live <see cref="ExposureMeter"/>
/// (which judges the frame in front of you), this asks what exposure keeps the target's PEAK under a
/// safe fraction of full well even after the seeing tightens later in the sequence -- the common
/// cause of unattended frames drifting into saturation.
///
/// Physics: total aperture flux scales linearly with exposure and is independent of seeing, but the
/// PEAK scales as flux / FWHM^2. So when the core tightens the peak climbs at constant flux. We
/// anchor on the measured frame and scale both levers:
///     peak(t) = (t / t0) * [ sky + (peak0 - sky) * margin ]
/// where `margin` = (FWHM0 / FWHM_best)^2 is how much the peak can rise as the core tightens to the
/// best realistic seeing. In Margin mode the user supplies `margin` directly; in BestSeeing mode we
/// derive FWHM0 from the measured peak and total flux (Gaussian: peak = flux * 0.8825 / FWHM^2) and
/// FWHM_best from the site's best seeing via the plate scale. Only the star signal is scaled by the
/// margin; the sky pedestal is not (it does not concentrate), though both scale with exposure.
///
/// #34: given how long the target will be imaged (<see cref="AirmassRun"/>), the margin also covers
/// the target climbing to its lowest airmass X_min during the run: seeing tightens as X^0.6 (peak
/// ×(X0/X_min)^1.2) and extinction drops (flux ×10^(0.4·k·ΔX)). In Margin mode the user's margin
/// is then the night-to-night seeing allowance on top of that; in BestSeeing mode the best seeing
/// is read as a zenith value and scaled to X_min^0.6, with the extinction factor applied on top.
/// </summary>
public static class ExposurePlanner
{
    public const double DefaultMargin = 1.5;
    public const double DefaultSafeFraction = 0.70;

    /// <summary>Gaussian volume-to-peak constant: a 2-D Gaussian of total flux F and FWHM w (px) has
    /// peak A = F * (4 ln 2 / pi) / w^2. 4 ln 2 / pi = 0.882542.</summary>
    private const double GaussPeakConst = 0.882542;

    /// <param name="peakElectrons">Sky-INCLUSIVE peak pixel, in electrons.</param>
    /// <param name="skyElectrons">Sky/bias pedestal, in electrons (same basis as the peak).</param>
    /// <param name="totalFluxElectrons">Sky-SUBTRACTED aperture sum, in electrons (BestSeeing mode
    /// only, to derive the effective FWHM). May be null in Margin mode.</param>
    /// <param name="fullWellElectrons">Saturation ceiling, in electrons.</param>
    /// <param name="currentExptimeSeconds">Exposure that produced this frame.</param>
    /// <param name="pixelScaleArcsec">Arcsec per pixel; required for BestSeeing mode, ignored in
    /// Margin mode.</param>
    public static PlannerResult Compute(
        double? peakElectrons, double? skyElectrons, double? totalFluxElectrons,
        double? fullWellElectrons, double? currentExptimeSeconds,
        PlannerMode mode, double margin, double bestSeeingArcsec, double? pixelScaleArcsec,
        double safeFraction,
        AirmassRun? run = null, string? airmassNote = null, TimeSpan? localOffset = null,
        double? targetElectrons = null)
    {
        static PlannerResult NA(string why) =>
            new(false, null, null, 1.0, PlannerRisk.Unknown, "Exposure planner unavailable", why);

        if (peakElectrons is not double peak || skyElectrons is not double sky ||
            fullWellElectrons is not double fw || fw <= 0)
            return NA("Needs gain and full well set (electron scale).");
        if (currentExptimeSeconds is not double t0 || t0 <= 0)
            return NA("Needs the frame's exposure time (EXPTIME).");

        double signal = peak - sky;                    // part of the peak that scales with exposure+FWHM
        if (signal <= 0)
            return NA("No measurable star signal above sky at the aperture centre.");

        safeFraction = Math.Clamp(safeFraction, 0.1, 0.99);

        // Resolve the concentration margin (>= 1: the peak can only rise, never fall, as seeing improves).
        double appliedMargin;
        string basis;
        // True when the best-seeing setting is already as loose as (or looser than) THIS frame's seeing,
        // so the margin clamps to 1.0 and the best-seeing knob stops moving the result -- this frame is
        // already the saturation worst case. Surfaced in the detail so the clamp isn't silent.
        bool seeingAlreadyBest = false;
        if (mode == PlannerMode.BestSeeing)
        {
            if (pixelScaleArcsec is not double scale || scale <= 0)
                return NA("Best-seeing mode needs a plate scale (plate-solve the frame, or it's taken from FOCALLEN/XPIXSZ).");
            if (totalFluxElectrons is not double flux || flux <= 0)
                return NA("Best-seeing mode needs the aperture flux to estimate the current FWHM.");
            double fwhm0 = Math.Sqrt(GaussPeakConst * flux / signal);   // effective Gaussian FWHM, px
            // #34: best seeing is a zenith value; at the run's lowest airmass it is X_min^0.6 wider.
            double bestAtXMin = run is null ? bestSeeingArcsec : bestSeeingArcsec * Math.Pow(run.XMin, AirmassModel.SeeingExponent);
            double fwhmBest = bestAtXMin / scale;                       // best-case FWHM, px
            double rawMargin = fwhmBest > 0 ? (fwhm0 / fwhmBest) * (fwhm0 / fwhmBest) : 1.0;
            seeingAlreadyBest = rawMargin <= 1.0;
            appliedMargin = Math.Max(1.0, rawMargin) * (run?.ExtinctionFactor ?? 1.0);
            double fwhm0Arcsec = fwhm0 * scale;
            string bestText = run is null ? $"{bestSeeingArcsec:0.0}\"" : $"{bestSeeingArcsec:0.0}\" at zenith = {bestAtXMin:0.0}\" at airmass {run.XMin:0.00}";
            basis = seeingAlreadyBest
                ? $"this frame's seeing ≈{fwhm0Arcsec:0.0}\" ({fwhm0:0.0} px) is already tighter than your best seeing ({bestText})"
                : $"best seeing {bestText} (≈{fwhmBest:0.0} px) vs current ≈{fwhm0:0.0} px";
            if (run is not null && run.ExtinctionFactor > 1.0005)
                basis += $", then extinction ×{run.ExtinctionFactor:0.00}";
        }
        else
        {
            double userMargin = Math.Max(1.0, margin);
            appliedMargin = userMargin * (run is null ? 1.0 : run.SeeingFactor * run.ExtinctionFactor);
            basis = run is null
                ? $"margin ×{userMargin:0.0#}"
                : $"airmass ×{run.SeeingFactor * run.ExtinctionFactor:0.00} then margin ×{userMargin:0.0#} = ×{appliedMargin:0.00}";
        }

        // Peak at best-case seeing, at the CURRENT exposure. Only the signal is scaled by the margin.
        double peakAtBest = sky + signal * appliedMargin;
        double pctAtBest = peakAtBest / fw * 100.0;

        // Exposure that brings that worst-case peak down to safeFraction * full well (peak is linear
        // in exposure).
        double recommended = t0 * (safeFraction * fw) / peakAtBest;

        PlannerRisk risk =
            pctAtBest >= 100.0 ? PlannerRisk.High :
            pctAtBest >= safeFraction * 100.0 ? PlannerRisk.Moderate :
            PlannerRisk.Low;

        string headline = recommended >= t0 - 0.05
            ? $"Current {t0:0.#}s is safe to leave running."
            : $"Set ~{recommended:0.#}s (now {t0:0.#}s) to avoid saturation during the night.";

        string riskWord = risk switch
        {
            PlannerRisk.High => "HIGH -- would clip at best seeing",
            PlannerRisk.Moderate => $"ELEVATED -- over the {safeFraction * 100:0}% target at best seeing",
            _ => "LOW",
        };
        // When the seeing clamp is active the peak can't climb, so "at best seeing the peak WOULD reach"
        // overstates it -- it's already there. Say that plainly (and why the best-seeing knob is inert).
        bool extinctionRise = run is not null && run.ExtinctionFactor > 1.0005;
        string detail = seeingAlreadyBest && !extinctionRise
            ? $"The peak is already at ~{pctAtBest:0}% of full well and can't concentrate further -- "
                + $"{basis}, so changing the best-seeing value won't move this. Set-and-forget risk: {riskWord}."
            : $"At best seeing the peak would reach ~{pctAtBest:0}% of full well ({basis}). "
                + $"Set-and-forget risk: {riskWord}.";
        detail += " " + AirmassSentence(run, airmassNote, localOffset);

        // The other end of the run: a setting target gives less signal at its highest airmass.
        if (run is not null && run.XMax > run.X0 + 0.0005 && totalFluxElectrons is double f0 && f0 > 0)
        {
            double tUse = Math.Min(recommended, t0);
            double fEnd = f0 * (tUse / t0) * run.SignalAtXMaxFactor;
            detail += $" At the run's highest airmass ({run.XMax:0.00} at {Fmt(run.XMaxUtc, localOffset)}) the star "
                    + $"gives ~{fEnd:N0} e- per {tUse:0.#}s frame (×{run.SignalAtXMaxFactor:0.00} from extinction)";
            // Only news when the run itself takes the star under the target (it was at or above it
            // in the measured frame); a star already short of target is the Exposure Meter's job.
            detail += targetElectrons is double te && te > 0 && fEnd < te && f0 * (tUse / t0) >= te
                ? $" -- it drops below your {te:N0} e- target as it sets."
                : ".";
        }

        return new PlannerResult(true, recommended, pctAtBest, appliedMargin, risk, headline, detail);
    }

    private static string Fmt(DateTime utc, TimeSpan? localOffset) =>
        localOffset is TimeSpan off ? (utc + off).ToString("HH:mm") + " local" : utc.ToString("HH:mm") + " UT";

    private static string AirmassSentence(AirmassRun? run, string? note, TimeSpan? localOffset)
    {
        if (run is null)
            return $"Airmass change is not included{(string.IsNullOrEmpty(note) ? "" : $" ({note})")}.";
        if (run.XMin >= run.X0 - 0.0005)
            return $"Airmass {run.X0:0.00} now and only higher until {Fmt(run.EndUtc, localOffset)}, so the "
                 + $"climb adds nothing (k = {run.K:0.00}, {run.KSource}).";
        return $"Airmass {run.X0:0.00} -> {run.XMin:0.00} at {Fmt(run.XMinUtc, localOffset)} "
             + $"(run ends {Fmt(run.EndUtc, localOffset)}): seeing ×{run.SeeingFactor:0.00}, "
             + $"extinction ×{run.ExtinctionFactor:0.00} (k = {run.K:0.00}, {run.KSource}).";
    }
}
