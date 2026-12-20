using System.Globalization;
using System.Text.Json;
using FitsPhotometry.Core;
using FitsPhotometry.Core.Camera;
using FitsPhotometry.Core.Fits;
using FitsPhotometry.Core.Meter;
using FitsPhotometry.Core.Photometry;

namespace FluxLab.Cli;

/// <summary>
/// FluxLab headless CLI (issue #6). Reuses FitsPhotometry.Core -- the exact same photometry,
/// exposure-meter and exposure-planner code the GUI runs -- to turn one FITS frame into a JSON
/// result on stdout: aperture measurement, electron count, exposure-meter verdict, and the
/// set-and-forget exposure-planner recommendation. Image in -> JSON out, nothing GUI-dependent.
///
/// This is the low-risk foundation for unattended/scripted use (e.g. a NINA External Script step),
/// and a fallback for the in-process NINA plugin. Target selection: explicit pixel (--target x,y),
/// catalogue coordinates via the frame's WCS (--radec ra,dec), or the default brightest-star-near-
/// centre when neither is given.
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
            {
                Console.Error.WriteLine(Usage);
                return args.Length == 0 ? 2 : 0;
            }

            // The verb is optional: "analyze" is the only command today, so a bare path works too.
            int i = 0;
            if (args[0].Equals("analyze", StringComparison.OrdinalIgnoreCase)) i = 1;

            var opt = Options.Parse(args, i);
            var result = Analyze(opt);
            Console.WriteLine(ToJson(result, opt.Pretty));
            return 0;
        }
        catch (CliError e)
        {
            Console.WriteLine(ToJson(new Dictionary<string, object?> { ["ok"] = false, ["error"] = e.Message }, pretty: true));
            return 1;
        }
        catch (Exception e)
        {
            Console.WriteLine(ToJson(new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["error"] = $"{e.GetType().Name}: {e.Message}",
            }, pretty: true));
            return 1;
        }
    }

    private static Dictionary<string, object?> Analyze(Options opt)
    {
        if (string.IsNullOrWhiteSpace(opt.File)) throw new CliError("No FITS file given.");
        if (!File.Exists(opt.File)) throw new CliError($"File not found: {opt.File}");

        var header = FitsHeader.Read(opt.File);
        var img = FitsImage.Load(opt.File);
        if (img.Width <= 0 || img.Height <= 0 || img.Pixels.Length == 0)
            throw new CliError("No readable image data in this file (empty, or an unsupported compression variant).");

        int w = img.Width, h = img.Height;
        float[] px = img.Pixels;

        // ── Camera profile: load, resolve from the header/pixels, then apply explicit overrides ──
        var profile = opt.ProfilePath is { } pp ? CameraProfile.LoadFromJson(pp) : new CameraProfile();

        if (opt.ReadNoise is { } rnOpt) profile.ReadNoiseElectrons = rnOpt;
        if (opt.LockProfile)
        {
            // #32: the profile's values win; the header can't override them.
            CameraProfileResolver.ApplyLockedProfile(profile, profile.GainEPerAdu, profile.AduScale,
                profile.FullWellElectrons, header, "locked profile (--lock-profile)", profile.ReadNoiseElectrons);
        }
        else
        {
            CameraProfileResolver.ResolveAduScale(profile, header, px, w, h);
            CameraProfileResolver.ResolveGain(profile, header);
        }
        if (opt.Gain is { } g) { profile.GainEPerAdu = g; profile.GainSource = "manual (CLI)"; }
        if (!opt.LockProfile) CameraProfileResolver.ResolveFullWell(profile, header);
        if (opt.FullWell is { } fw) { profile.FullWellElectrons = fw; profile.FullWellSource = "manual (CLI)"; }
        if (opt.TargetElectrons is { } te) profile.TargetElectrons = te;

        // Planner settings overrides
        if (opt.PlannerMode is { } pm) profile.PlannerMode = pm;
        if (opt.Margin is { } m) profile.PlannerMargin = m;
        if (opt.BestSeeing is { } bs) profile.PlannerBestSeeingArcsec = bs;
        if (opt.SafeFraction is { } sf) profile.PlannerSafeFraction = sf;

        var wcs = WcsSolution.TryParse(header);

        // ── Target seed ─────────────────────────────────────────────────────────────────────────
        double seedX, seedY;
        string targetMode;
        int peakSearch;
        if (opt.TargetXy is { } xy)
        {
            (seedX, seedY) = xy;
            targetMode = "xy";
            peakSearch = 6;                 // explicit click-like seed: tight window
        }
        else if (opt.RaDec is { } rd)
        {
            if (wcs is null) throw new CliError("--radec needs a plate-solved frame (no WCS in this header).");
            (seedX, seedY) = wcs.WorldToPixel(rd.Ra, rd.Dec);
            targetMode = "radec";
            peakSearch = 15;                // catalogue seed has a larger error budget
        }
        else
        {
            (seedX, seedY) = BrightestNearCentre(px, w, h);
            targetMode = "brightest";
            peakSearch = 15;
        }

        // ── Centroid + aperture ─────────────────────────────────────────────────────────────────
        var c = StarCentroid.TryCentroid(px, w, h, seedX, seedY, profile.EffectiveGainEPerStoredUnit, peakSearch);
        bool starFound = c is not null;
        ApertureGeometry aperture = c is { } cen
            ? new ApertureGeometry(cen.CenterX, cen.CenterY, cen.Radius, cen.AnnulusInner, cen.AnnulusOuter).Normalized()
            // No star-like signal at the seed: measure at the raw seed with a modest default aperture
            // so the caller still gets numbers (and starFound=false to flag it), matching the GUI's
            // "keep radius, recenter to the click" fallback.
            : new ApertureGeometry(seedX, seedY, 6.0, 12.0, 22.0);

        var r = PhotometryEngine.Analyze(px, w, h, header, aperture, profile)
                ?? throw new CliError("Aperture fell outside the frame (no valid pixels).");

        var ap = r.Aperture;
        double? exptime = ExposureMeter.GetExptime(header);

        // ── Exposure planner (set-and-forget, seeing-margin) ─────────────────────────────────────
        double? skyE = r.PeakElectrons is double pe && ap.Peak != 0
            ? pe * (ap.SkyMedian / ap.Peak)
            : null;
        var plan = ExposurePlanner.Compute(
            r.PeakElectrons, skyE, r.Electrons, profile.FullWellElectrons, exptime,
            profile.PlannerMode, profile.PlannerMargin, profile.PlannerBestSeeingArcsec,
            wcs?.PixelScaleArcsec, profile.PlannerSafeFraction);

        (double Ra, double Dec)? centerRaDec = wcs?.PixelToWorld(aperture.CenterX, aperture.CenterY);

        // ── Assemble JSON ────────────────────────────────────────────────────────────────────────
        return new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["file"] = Path.GetFullPath(opt.File),
            ["width"] = w,
            ["height"] = h,
            ["exptimeSeconds"] = exptime,
            ["starFound"] = starFound,
            ["target"] = new Dictionary<string, object?>
            {
                ["mode"] = targetMode,
                ["seedX"] = Round(seedX, 2),
                ["seedY"] = Round(seedY, 2),
            },
            ["aperture"] = new Dictionary<string, object?>
            {
                ["centerX"] = Round(aperture.CenterX, 2),
                ["centerY"] = Round(aperture.CenterY, 2),
                ["radius"] = Round(aperture.Radius, 2),
                ["annulusInner"] = Round(aperture.AnnulusInner, 2),
                ["annulusOuter"] = Round(aperture.AnnulusOuter, 2),
                ["nAperturePixels"] = Round(ap.NAperturePixels, 1),
                ["skyMedian"] = Round(ap.SkyMedian, 3),
                ["skySigma"] = Round(ap.SkySigma, 3),
                ["peakAdu"] = Round(ap.Peak, 2),
            },
            ["camera"] = new Dictionary<string, object?>
            {
                ["gainEPerAdu"] = profile.GainEPerAdu,
                ["gainSource"] = profile.GainSource,
                ["aduScale"] = profile.AduScale,
                ["effectiveGainEPerStoredUnit"] = profile.EffectiveGainEPerStoredUnit,
                ["readNoiseElectrons"] = profile.ReadNoiseElectrons,
                ["aduScaleSource"] = profile.AduScaleSource,
                ["fullWellElectrons"] = Round(profile.FullWellElectrons, 1),
                ["fullWellSource"] = profile.FullWellSource,
                ["targetElectrons"] = profile.TargetElectrons,
                ["colourFilter"] = CameraProfileResolver.DescribeColorFilter(header),
                ["compression"] = header.IsFromCompressedContainer
                    ? CompressedImage.Describe(header.Get("ZCMPTYPE").Trim().ToUpperInvariant()) : null,
            },
            ["photometry"] = new Dictionary<string, object?>
            {
                ["electrons"] = Round(r.Electrons, 1),
                ["peakElectrons"] = Round(r.PeakElectrons, 1),
                ["snr"] = Round(r.Snr, 2),
                ["precisionMmag"] = Round(r.PrecisionMmag, 2),
                ["precisionPpt"] = Round(r.PrecisionPpt, 3),
            },
            ["wcs"] = new Dictionary<string, object?>
            {
                ["solved"] = wcs is not null,
                ["pixelScaleArcsec"] = Round(wcs?.PixelScaleArcsec, 4),
                ["hasSip"] = wcs?.HasSip,
                ["centerRa"] = Round(centerRaDec?.Ra, 6),
                ["centerDec"] = Round(centerRaDec?.Dec, 6),
            },
            ["meter"] = new Dictionary<string, object?>
            {
                ["state"] = r.Meter.State.ToString(),
                ["detail"] = r.Meter.Detail,
                ["recommendation"] = r.Meter.Recommendation,
                ["suggestedExposureSeconds"] = Round(r.Meter.SuggestedExposureSeconds, 2),
                ["saturationPercent"] = Round(r.Meter.SaturationPercent, 1),
                ["saturationBasis"] = r.Meter.SaturationBasis,
            },
            ["planner"] = new Dictionary<string, object?>
            {
                ["available"] = plan.Available,
                ["mode"] = profile.PlannerMode.ToString(),
                ["recommendedSeconds"] = Round(plan.RecommendedSeconds, 2),
                ["peakPctAtBest"] = Round(plan.PeakPctAtBest, 1),
                ["appliedMargin"] = Round(plan.AppliedMargin, 3),
                ["risk"] = plan.Risk.ToString(),
                ["headline"] = plan.Headline,
                ["detail"] = plan.Detail,
            },
        };
    }

    /// <summary>Brightest finite pixel within the central half of the frame -- a seed for the
    /// no-target-given case that avoids snapping onto a bright star in the corners/edges.</summary>
    private static (double X, double Y) BrightestNearCentre(float[] px, int w, int h)
    {
        int x0 = w / 4, x1 = w - w / 4, y0 = h / 4, y1 = h - h / 4;
        double best = double.NegativeInfinity;
        int bx = w / 2, by = h / 2;
        for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                float v = px[y * w + x];
                if (float.IsFinite(v) && v > best) { best = v; bx = x; by = y; }
            }
        return (bx, by);
    }

    private static object? Round(double? v, int digits)
        => v is { } d && double.IsFinite(d) ? Math.Round(d, digits) : null;

    private static string ToJson(Dictionary<string, object?> obj, bool pretty)
        => JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = pretty });

    private const string Usage = """
        FluxLab headless CLI -- aperture photometry + exposure advice from one FITS frame.

        Usage:
          fluxlab-cli analyze <file.fits> [options]
          fluxlab-cli <file.fits> [options]          (the 'analyze' verb is optional)

        Target (pick one; defaults to the brightest star near the frame centre):
          --target X,Y            aperture seed at pixel X,Y (0-based)
          --radec RA,DEC          aperture seed from the frame's WCS (degrees); needs a plate solve

        Camera / target overrides (otherwise taken from the header + a --profile file):
          --profile <path.json>   load a saved CameraProfile (gain/ADU scale/full well/target/planner)
          --lock-profile          use the --profile file's gain / ADU scale / full well whatever the
                                  FITS header says (no EGAIN override, no ADU-scale detection)
          --gain <e-/ADU>         override EGAIN
          --full-well <e->        override full-well electrons
          --read-noise <e->       read noise at this gain (used to estimate ADU scale on calibrated
                                  frames; default: the profile's, else 2 e- assumed)
          --target-electrons <e-> override the aperture-electron target (default 100000)

        Exposure planner (set-and-forget, seeing margin):
          --planner-mode margin|bestseeing
          --margin <x>            margin-mode rise factor (>=1, default 1.5)
          --best-seeing <arcsec>  best-seeing-mode tightest FWHM (needs a plate scale)
          --safe-fraction <0..1>  max peak fraction of full well at best seeing (default 0.70)

        Output:
          --pretty                indent the JSON (default: single line)

        Writes one JSON object to stdout. Exit 0 on success, 1 on error (with {"ok":false,...}).
        """;
}
