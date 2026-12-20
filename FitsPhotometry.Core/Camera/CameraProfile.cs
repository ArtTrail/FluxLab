using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using FitsPhotometry.Core.Meter;

namespace FitsPhotometry.Core.Camera;

/// <summary>
/// The small set of camera/target-specific values the exposure meter needs, kept separate from
/// general app settings so it's shareable between the desktop app and (eventually) a NINA
/// plugin -- calibrate once per camera/gain combination, save, and any consumer can load the
/// same file. Mirrors the Gain/ADU-scale/Full-well/Target-electron fields from the Python app's
/// Aperture Photometry panel.
/// </summary>
public sealed class CameraProfile
{
    /// <summary>Electrons collected per ADU count. Usually auto-filled from the FITS header's
    /// EGAIN keyword; null if never resolved and never typed in.</summary>
    public double? GainEPerAdu { get; set; }

    /// <summary>How the current GainEPerAdu value was obtained: "FITS header (EGAIN)", "manual
    /// entry", or "" if unset.</summary>
    public string GainSource { get; set; } = "";

    /// <summary>Left-shift divisor recovering a sensor's native ADC reading from a wider stored
    /// container (e.g. 16 for a 12-bit ADC packed into 16-bit). Null/unset on a fresh profile,
    /// or "unverified" pending confirmation on a calibrated file -- see CameraProfileResolver.</summary>
    public double? AduScale { get; set; }

    /// <summary>"auto-detected", "manual entry", or "unverified (calibrated -- check a raw
    /// frame)".</summary>
    public string AduScaleSource { get; set; } = "";

    /// <summary>
    /// Electrons per STORED pixel unit = GainEPerAdu / AduScale (#31). EGAIN is electrons per real
    /// ADC count; a 12-bit camera stores counts x16 (14-bit x4), so anything that multiplies stored
    /// pixel values by a gain must use this, not the raw EGAIN (#29: the aperture-radius search did,
    /// and picked apertures that were too small). For the ASI183MM at gain 0: 3.62 / 16 = 0.226.
    /// Derived, never stored.
    /// </summary>
    [JsonIgnore]
    public double? EffectiveGainEPerStoredUnit =>
        GainEPerAdu is double g ? g / (AduScale is > 0 ? AduScale.Value : 1.0) : null;

    /// <summary>Read noise in electrons at this camera's gain setting, from the maker's
    /// gain / read-noise chart. Optional: used by the sky-noise ADU-scale estimate on calibrated
    /// frames (#30), which otherwise assumes <see cref="SkyNoiseGainEstimator.AssumedReadNoiseE"/>.
    /// Not used by the SNR / precision readouts -- the measured sky noise already contains it.</summary>
    public double? ReadNoiseElectrons { get; set; }

    /// <summary>Optional. The effective per-pixel saturation ceiling in electrons at this gain
    /// setting. Enables a true saturation check in electrons that works on calibrated/float files.
    ///
    /// v2.0.1: this is now largely auto-derived rather than purely user-supplied. No capture
    /// software writes a full-well keyword (verified across two cameras and two capture programs --
    /// 95 header cards on an ASI2600 frame contained no FULLWELL/SATURATE/MAXADU/MAXLIN of any
    /// kind), but the ceiling that actually matters is
    ///     min(physical pixel capacity, ADC ceiling x EGAIN)
    /// and the right-hand term comes straight from BITPIX + EGAIN. Above the lowest gains the ADC
    /// saturates first, so the derived value IS the correct answer; at gain 0 the two coincide by
    /// design. See CameraProfileResolver.ResolveFullWell.</summary>
    public double? FullWellElectrons { get; set; }

    /// <summary>How FullWellElectrons was obtained: "derived (ADC ceiling x gain)", "manual entry
    /// (pixel-limited)", "manual entry", or "" if unset.</summary>
    public string FullWellSource { get; set; } = "";

    /// <summary>Total aperture-summed electron count being aimed for per exposure. Default
    /// 100,000 -- the point past which photon noise from the target star is usually no longer
    /// the dominant error source in ground-based differential photometry.</summary>
    public double TargetElectrons { get; set; } = 100_000;

    // ── Exposure planner settings (v2.3.0) ───────────────────────────────────────────────────────
    // The planner answers a different question than the live meter: "what exposure stays safe all
    // night even when the seeing tightens after I leave?" It keys off BEST-case seeing, because a
    // single spot-check is taken in whatever seeing happens at that moment. See ExposurePlanner.

    /// <summary>How the planner derives the peak-concentration headroom. Margin = the user states a
    /// factor directly ("peak may rise up to Nx"); BestSeeing = derived from the site's best seeing
    /// vs the measured frame. Margin is the default: it needs no site characterization.</summary>
    public PlannerMode PlannerMode { get; set; } = PlannerMode.Margin;

    /// <summary>Margin mode: the factor the peak may rise by as the core tightens (>= 1). Default
    /// 1.5 (peak may climb 50%), deliberately generous because measured peaks rise somewhat faster
    /// than FWHM^2 alone predicts (sub-pixel sampling + flux scatter).</summary>
    public double PlannerMargin { get; set; } = 1.5;

    /// <summary>Best-seeing mode: the tightest FWHM the site realistically delivers, in arcsec.
    /// Converted to pixels via the frame's plate scale.</summary>
    public double PlannerBestSeeingArcsec { get; set; } = 2.0;

    /// <summary>The fraction of full well the peak must stay under at best-case seeing. Default
    /// 0.70 -- below the live meter's 85% near-saturation line, since this is the worst case.</summary>
    public double PlannerSafeFraction { get; set; } = 0.70;

    public static CameraProfile LoadFromJson(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<CameraProfile>(json) ?? new CameraProfile();
    }

    public void SaveToJson(string path)
    {
        var json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(path, json);
    }
}
