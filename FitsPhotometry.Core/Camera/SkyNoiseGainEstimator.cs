using System;
using System.Collections.Generic;
using FitsPhotometry.Core.Fits;

namespace FitsPhotometry.Core.Camera;

/// <summary>
/// #30: works out the ADU scale of a CALIBRATED frame from its sky noise, where the bit-pattern
/// test (<see cref="Photometry.AduScaleDetector"/>) can't work because dark subtraction and flat
/// division destroy the x16 / x4 pattern. Ported from VariLab 1.7.0's DetectorCheckService
/// (sky-noise branch), which was verified on a ZWO ASI183MM Pro (EGAIN 3.62, x16; sky noise
/// 20.4 ADU vs 2.1 predicted from 3.62 and 15.3 from 3.62/16) and a QHY600M.
///
/// Method: in star-free boxes, the robust sky noise sigma (ADU) and sky level S (ADU above any
/// PEDESTAL) satisfy sigma^2 = S/g + (R/g)^2 for g = electrons per stored unit, R = read noise (e-).
/// The camera profile's Read noise is used; when it is blank, <see cref="AssumedReadNoiseE"/>
/// (2 e-, typical of modern CMOS) is assumed. It matters on short, low-sky frames: measured on real ASI183MM gain-111 calibrated
/// frames (true 1.00858/16 = 0.063), R = 0 gave 0.029-0.043 on 6-8 s frames (too low to choose a
/// scale) and 0.058 on a 45 s frame, while R = 1.6-2 gave 0.052-0.083 on all of them. With a known
/// EGAIN the estimate only has to pick the nearest of EGAIN/1, /4 and /16 (a factor of 4 apart);
/// when the match isn't clear it gives no answer rather than a guess.
/// </summary>
public static class SkyNoiseGainEstimator
{
    public sealed record Result(int? AduScale, double SkyNoiseGain, double ReferenceGain, string Detail);

    private const int Box = 48, Step = 120, MinBoxes = 20;

    /// <summary>Read noise assumed for the estimate, in electrons.</summary>
    public const double AssumedReadNoiseE = 2.0;

    /// <summary>Electrons per stored unit from the sky noise, or null when there are too few clean
    /// sky boxes or the answer is outside any real camera's range (e.g. a normalized frame).</summary>
    public static double? EstimateGain(float[] pixels, int width, int height, double pedestal = 0,
                                       double readNoiseE = AssumedReadNoiseE)
    {
        if (width <= 0 || height <= 0 || pixels.Length < width * height) return null;
        int my = Math.Min(200, height / 8), mx = Math.Min(200, width / 8);
        var sigmas = new List<double>();
        var levels = new List<double>();
        var buf = new double[Box * Box];
        var dev = new double[Box * Box];

        for (int y0 = my; y0 + Box < height - my; y0 += Step)
            for (int x0 = mx; x0 + Box < width - mx; x0 += Step)
            {
                int k = 0; double max = double.MinValue; bool bad = false;
                for (int y = y0; y < y0 + Box && !bad; y++)
                    for (int x = x0; x < x0 + Box; x++)
                    {
                        double v = pixels[y * width + x];
                        if (!double.IsFinite(v)) { bad = true; break; }
                        buf[k++] = v; if (v > max) max = v;
                    }
                if (bad) continue;
                Array.Sort(buf);
                double med = buf[buf.Length / 2];
                for (int i = 0; i < buf.Length; i++) dev[i] = Math.Abs(buf[i] - med);
                Array.Sort(dev);
                double s = 1.4826 * dev[dev.Length / 2];
                if (s > 0 && max < med + 12 * s) { sigmas.Add(s); levels.Add(med); }   // reject boxes with a star
            }
        if (sigmas.Count < MinBoxes) return null;

        double sig = Median(sigmas), lvl = Math.Max(0.0, Median(levels) - pedestal);
        double r2 = readNoiseE * readNoiseE;
        double g = (lvl + Math.Sqrt(lvl * lvl + 4 * sig * sig * r2)) / (2 * sig * sig);
        return double.IsFinite(g) && g is >= 0.01 and <= 50 ? g : null;
    }

    /// <summary>Choose the ADU scale (1, 4 or 16) whose EGAIN/scale best matches the sky-noise gain.
    /// <see cref="Result.AduScale"/> is null when the match isn't clear. Returns null when the sky
    /// noise can't be measured at all.</summary>
    public static Result? EstimateAduScale(float[] pixels, int width, int height, double referenceGain, double pedestal = 0,
                                           double readNoiseE = AssumedReadNoiseE)
    {
        if (referenceGain <= 0) return null;
        if (EstimateGain(pixels, width, height, pedestal, readNoiseE) is not double sky) return null;

        var cands = new List<(int S, double G, double D)>();
        foreach (int s in new[] { 1, 4, 16 })
            cands.Add((s, referenceGain / s, Math.Abs(Math.Log(sky / (referenceGain / s)))));
        cands.Sort((a, b) => a.D.CompareTo(b.D));
        var best = cands[0];
        bool clear = best.D < Math.Log(2.2) && cands[1].D - best.D > 0.5;

        return clear
            ? new Result(best.S, sky, referenceGain,
                $"sky noise gives ~{sky:0.###} e- per stored unit, matching {referenceGain:0.###} / {best.S} = {best.G:0.###}")
            : new Result(null, sky, referenceGain,
                $"sky noise gives ~{sky:0.###} e- per stored unit, which doesn't clearly match {referenceGain:0.###} / 1, 4 or 16");
    }

    /// <summary>True when the header says the frame was calibrated: keywords written by common
    /// calibration tools, or HISTORY/COMMENT lines about dark/flat/bias correction. Used to stop an
    /// integer-saved calibrated frame (pattern gone, but BITPIX > 0) being read as "scale 1".</summary>
    public static bool LooksCalibrated(FitsHeader header)
    {
        foreach (var k in new[] { "DARKFILE", "FLATFILE", "BIASFILE", "CALSTAT", "FLATCOR", "DARKCOR", "BIASCOR", "PEDESTAL" })
            if (header.Has(k)) return true;
        foreach (var c in header.Cards)
        {
            if (c.Keyword is not ("HISTORY" or "COMMENT")) continue;
            string t = (c.Value ?? "").ToLowerInvariant();
            if (t.Contains("calibrat") || t.Contains("dark corrected") || t.Contains("flat corrected") ||
                t.Contains("dark subtracted") || t.Contains("bias subtracted") || t.Contains("flat-field"))
                return true;
        }
        return false;
    }

    private static double Median(List<double> v) { var a = v.ToArray(); Array.Sort(a); return a[a.Length / 2]; }
}
