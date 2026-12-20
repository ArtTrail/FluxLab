using System;
using System.Globalization;
using FitsPhotometry.Core.Fits;

namespace FitsPhotometry.Core.Meter;

/// <summary>How the target's airmass changes over a planned imaging run (#34).</summary>
/// <param name="X0">Airmass of the measured frame (mid-exposure).</param>
/// <param name="XMin">Lowest airmass during the run (where the peak is highest).</param>
/// <param name="XMinUtc">When <paramref name="XMin"/> is reached.</param>
/// <param name="XMax">Highest airmass during the run (where the signal is lowest).</param>
/// <param name="XMaxUtc">When <paramref name="XMax"/> is reached.</param>
/// <param name="FrameUtc">Mid-exposure time of the measured frame.</param>
/// <param name="EndUtc">End of the run.</param>
/// <param name="K">Extinction coefficient used, mag per airmass.</param>
/// <param name="KSource">Where <paramref name="K"/> came from, for the planner text.</param>
public sealed record AirmassRun(double X0, double XMin, DateTime XMinUtc, double XMax, DateTime XMaxUtc,
                                DateTime FrameUtc, DateTime EndUtc, double K, string KSource)
{
    /// <summary>Peak rise from seeing tightening between X0 and XMin: (X0/XMin)^(2·0.6).</summary>
    public double SeeingFactor => XMin < X0 ? Math.Pow(X0 / XMin, 2 * AirmassModel.SeeingExponent) : 1.0;
    /// <summary>Flux rise from lower extinction between X0 and XMin: 10^(0.4·k·ΔX).</summary>
    public double ExtinctionFactor => XMin < X0 ? Math.Pow(10, 0.4 * K * (X0 - XMin)) : 1.0;
    /// <summary>Flux at the run's highest airmass relative to the measured frame (≤ 1).</summary>
    public double SignalAtXMaxFactor => XMax > X0 ? Math.Pow(10, -0.4 * K * (XMax - X0)) : 1.0;
}

/// <summary>
/// Altitude/airmass of a fixed target over a time span, plus default extinction coefficients by
/// filter (#34). The J2000/ICRS position is precessed to the date (it moves ~0.35 deg in 25 years,
/// enough to matter); nutation, aberration and refraction (all under ~0.01 deg in altitude at the
/// airmasses that matter) are left out -- the airmass only scales a safety margin.
/// </summary>
public static class AirmassModel
{
    /// <summary>FWHM ∝ X^0.6 (Kolmogorov turbulence, seeing ∝ λ^-0.2 X^0.6).</summary>
    public const double SeeingExponent = 0.6;

    /// <summary>Greenwich mean sidereal time, degrees (IAU 1982 expression).</summary>
    public static double GmstDeg(DateTime utc)
    {
        double jd = utc.ToUniversalTime().ToOADate() + 2415018.5;
        double d = jd - 2451545.0, t = d / 36525.0;
        double g = 280.46061837 + 360.98564736629 * d + 0.000387933 * t * t - t * t * t / 38710000.0;
        g %= 360.0;
        return g < 0 ? g + 360.0 : g;
    }

    /// <summary>Geometric altitude (degrees) of RA/Dec (degrees) from latitude/longitude (degrees,
    /// east positive) at a UTC instant.</summary>
    public static double AltitudeDeg(double raDeg, double decDeg, double latDeg, double lonDeg, DateTime utc)
    {
        const double R = Math.PI / 180.0;
        (raDeg, decDeg) = PrecessFromJ2000(raDeg, decDeg, utc);
        double ha = (GmstDeg(utc) + lonDeg - raDeg) * R;
        double sinAlt = Math.Sin(latDeg * R) * Math.Sin(decDeg * R)
                      + Math.Cos(latDeg * R) * Math.Cos(decDeg * R) * Math.Cos(ha);
        return Math.Asin(Math.Clamp(sinAlt, -1, 1)) / R;
    }

    /// <summary>Precesses a J2000 (ICRS) position to the mean equator of date, rigorous IAU 1976
    /// angles (Meeus, Astronomical Algorithms, ch. 21).</summary>
    public static (double Ra, double Dec) PrecessFromJ2000(double raDeg, double decDeg, DateTime utc)
    {
        const double R = Math.PI / 180.0;
        double jd = utc.ToUniversalTime().ToOADate() + 2415018.5;
        double t = (jd - 2451545.0) / 36525.0;
        double zeta  = (2306.2181 * t + 0.30188 * t * t + 0.017998 * t * t * t) / 3600.0 * R;
        double z     = (2306.2181 * t + 1.09468 * t * t + 0.018203 * t * t * t) / 3600.0 * R;
        double theta = (2004.3109 * t - 0.42665 * t * t - 0.041833 * t * t * t) / 3600.0 * R;
        double a0 = raDeg * R, d0 = decDeg * R;
        double A = Math.Cos(d0) * Math.Sin(a0 + zeta);
        double B = Math.Cos(theta) * Math.Cos(d0) * Math.Cos(a0 + zeta) - Math.Sin(theta) * Math.Sin(d0);
        double C = Math.Sin(theta) * Math.Cos(d0) * Math.Cos(a0 + zeta) + Math.Cos(theta) * Math.Sin(d0);
        double ra = (Math.Atan2(A, B) + z) / R;
        double dec = Math.Asin(Math.Clamp(C, -1, 1)) / R;
        ra %= 360.0; if (ra < 0) ra += 360.0;
        return (ra, dec);
    }

    /// <summary>Airmass from altitude, Kasten &amp; Young (1989); null below the horizon.</summary>
    public static double? Airmass(double altDeg)
    {
        if (altDeg <= 0) return null;
        return 1.0 / (Math.Sin(altDeg * Math.PI / 180.0) + 0.50572 * Math.Pow(altDeg + 6.07995, -1.6364));
    }

    /// <summary>Lowest and highest airmass between the frame and the end of the run, stepping every
    /// minute. Returns null if the target is below the horizon at the frame, or if the run ends
    /// before the frame. Time below the horizon later in the run is skipped (nothing is imaged
    /// there); XMax is then the airmass at the last time above it.</summary>
    public static AirmassRun? Run(double raDeg, double decDeg, double latDeg, double lonDeg,
                                  DateTime frameUtc, DateTime endUtc, double k, string kSource)
    {
        if (endUtc <= frameUtc) return null;
        if (Airmass(AltitudeDeg(raDeg, decDeg, latDeg, lonDeg, frameUtc)) is not double x0) return null;
        double xMin = x0, xMax = x0;
        DateTime tMin = frameUtc, tMax = frameUtc;
        var step = TimeSpan.FromMinutes(1);
        for (var t = frameUtc + step; ; t += step)
        {
            if (t > endUtc) t = endUtc;
            if (Airmass(AltitudeDeg(raDeg, decDeg, latDeg, lonDeg, t)) is double x)
            {
                if (x < xMin) { xMin = x; tMin = t; }
                if (x > xMax) { xMax = x; tMax = t; }
            }
            if (t >= endUtc) break;
        }
        return new AirmassRun(x0, xMin, tMin, xMax, tMax, frameUtc, endUtc, k, kSource);
    }

    /// <summary>Typical extinction coefficient (mag/airmass) for a filter name, for a low-altitude
    /// site on a clear night. These are rough defaults -- the planner lets the user type their own.
    /// Returns the band it matched so the text can say what was assumed.</summary>
    public static (double K, string Band) DefaultExtinction(string? filter)
    {
        string f = (filter ?? "").Trim().ToUpperInvariant().Replace("'", "").Replace("’", "");
        return f switch
        {
            "U" => (0.50, "U"),
            "B" => (0.30, "B"),
            "V" => (0.20, "V"),
            "R" or "RC" => (0.14, "R"),
            "I" or "IC" => (0.09, "I"),
            "SG" or "G" or "GP" or "G'" => (0.23, "Sloan g'"),
            "SR" or "RP" => (0.13, "Sloan r'"),
            "SI" or "IP" => (0.09, "Sloan i'"),
            "SZ" or "Z" or "ZP" => (0.07, "Sloan z'"),
            "HA" or "H-ALPHA" or "HALPHA" => (0.12, "H-alpha"),
            "" => (0.20, "no filter keyword, V assumed"),
            _ => (0.20, $"'{filter!.Trim()}' (clear/unknown, V assumed)"),
        };
    }

    /// <summary>Parses "Imaging until": a clock time ("05:30", in the frame's local time, the next
    /// such time after the frame) or a duration ("4h", "4.5 h", "90m", "3h30m"). The frame's
    /// local-time offset is <paramref name="localOffset"/> (DATE-LOC − DATE-OBS when the header has
    /// both, else the PC's zone). Null when the text can't be read.</summary>
    public static DateTime? ParseRunEnd(string? text, DateTime frameUtc, TimeSpan localOffset)
    {
        string s = (text ?? "").Trim().ToLowerInvariant().Replace(" ", "");
        if (s.Length == 0) return null;

        // Clock time HH:mm.
        if (s.Contains(':') && TimeSpan.TryParseExact(s, new[] { @"h\:mm", @"hh\:mm" }, CultureInfo.InvariantCulture, out var clock)
            && clock < TimeSpan.FromDays(1))
        {
            var frameLocal = frameUtc + localOffset;
            var endLocal = frameLocal.Date + clock;
            if (endLocal <= frameLocal) endLocal = endLocal.AddDays(1);
            return endLocal - localOffset;
        }

        // Duration: any of "Nh", "Nm", "NhMm".
        double hours = 0; bool any = false;
        int i = 0;
        while (i < s.Length)
        {
            int j = i;
            while (j < s.Length && (char.IsDigit(s[j]) || s[j] == '.' || s[j] == ',')) j++;
            if (j == i || j >= s.Length) return null;
            if (!double.TryParse(s[i..j].Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return null;
            char u = s[j];
            int next = j + 1;
            if (u == 'h') { hours += v; if (next < s.Length && s[next] == 'r') next++; if (next < s.Length && s[next] == 's') next++; }
            else if (u == 'm') { hours += v / 60.0; while (next < s.Length && char.IsLetter(s[next])) next++; }
            else return null;
            any = true; i = next;
        }
        return any && hours > 0 ? frameUtc.AddHours(hours) : null;
    }

    /// <summary>Mid-exposure UTC of a frame: DATE-OBS (+ EXPTIME/2), or DATE-AVG if present.</summary>
    public static DateTime? FrameMidUtc(FitsHeader h)
    {
        static DateTime? P(string raw) =>
            DateTime.TryParse(raw.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
        if (h.Get("DATE-AVG") is { Length: > 0 } avg && P(avg) is DateTime a) return a;
        if (h.Get("DATE-OBS") is { Length: > 0 } obs && P(obs) is DateTime o)
            return o.AddSeconds((ExposureMeter.GetExptime(h) ?? 0) / 2.0);
        return null;
    }

    /// <summary>The frame's local-time offset from UTC: DATE-LOC − DATE-OBS (N.I.N.A. writes
    /// both), rounded to 15 min; else null.</summary>
    public static TimeSpan? HeaderLocalOffset(FitsHeader h)
    {
        string loc = h.Get("DATE-LOC").Trim(), obs = h.Get("DATE-OBS").Trim();
        if (loc.Length == 0 || obs.Length == 0) return null;
        if (!DateTime.TryParse(loc, CultureInfo.InvariantCulture, DateTimeStyles.None, out var l)) return null;
        if (!DateTime.TryParse(obs, CultureInfo.InvariantCulture, DateTimeStyles.None, out var u)) return null;
        double mins = Math.Round((l - u).TotalMinutes / 15.0) * 15.0;
        return Math.Abs(mins) <= 14 * 60 ? TimeSpan.FromMinutes(mins) : null;
    }
}
