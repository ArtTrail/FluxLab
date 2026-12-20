using System;
using System.Collections.Generic;

namespace FitsPhotometry.Core.Fits;

/// <summary>One Gaia DR3 source: position at its reference epoch (2016.0 for DR3), proper motion
/// (mu_alpha*, mu_delta in mas/yr; null for 2-parameter solutions), and G magnitude.</summary>
public sealed record GaiaSource(long SourceId, double Ra, double Dec, double? PmRa, double? PmDec,
                                double? GMag, double RefEpoch = 2016.0);

/// <summary>
/// #27: finds the Gaia DR3 counterpart of a catalogue target so Find Target can use Gaia's proper
/// motion when the naming catalogue (e.g. VSX) has none. Same method as VariLab #61.
/// </summary>
public static class GaiaTargetMatch
{
    /// <summary>Widest separation accepted as "the same star", after both are at the same epoch.</summary>
    public const double MaxMatchArcsec = 30.0;

    /// <summary>
    /// The Gaia source that is the target: nearest to (ra, dec) once each source is carried by its
    /// OWN proper motion from Gaia's epoch to <paramref name="catalogueEpochJyear"/> (the epoch the
    /// catalogue position is quoted at). Comparing at Gaia's epoch instead lets a faint background
    /// star beat a high-PM target -- in VariLab, HD 189733 (pmDec -250 mas/yr) sat 4.03" from its
    /// J2000 VSX position at 2016 and a G=19.18 star at 3.62" was taken instead.
    ///
    /// Magnitude sanity check: when <paramref name="catalogueMag"/> is known (V or G from the
    /// catalogue), sources more than <paramref name="magTolerance"/> mag from it are skipped -- the
    /// tolerance allows for V-G colour (about 1 mag for an M dwarf) and variable-star amplitude.
    /// Returns null when nothing lies within <see cref="MaxMatchArcsec"/>.
    /// </summary>
    public static (GaiaSource Source, double SepArcsec)? Match(
        IReadOnlyList<GaiaSource> sources, double ra, double dec, double catalogueEpochJyear,
        double? catalogueMag = null, double magTolerance = 2.5)
    {
        GaiaSource? best = null;
        double bestSep = double.MaxValue;
        foreach (var s in sources)
        {
            if (catalogueMag is double m && s.GMag is double g && Math.Abs(g - m) > magTolerance) continue;
            var (r, d) = s.PmRa is double pr && s.PmDec is double pd
                ? Astrometry.ApplyProperMotion(s.Ra, s.Dec, pr, pd, s.RefEpoch, catalogueEpochJyear)
                : (s.Ra, s.Dec);
            double sep = SeparationArcsec(ra, dec, r, d);
            if (sep < bestSep) { bestSep = sep; best = s; }
        }
        return best is not null && bestSep <= MaxMatchArcsec ? (best, bestSep) : null;
    }

    /// <summary>Great-circle separation (haversine), arcsec.</summary>
    public static double SeparationArcsec(double ra1, double dec1, double ra2, double dec2)
    {
        const double D = Math.PI / 180.0;
        double dDec = (dec2 - dec1) * D, dRa = (ra2 - ra1) * D;
        double a = Math.Sin(dDec / 2) * Math.Sin(dDec / 2)
                 + Math.Cos(dec1 * D) * Math.Cos(dec2 * D) * Math.Sin(dRa / 2) * Math.Sin(dRa / 2);
        return 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a)) / D * 3600.0;
    }
}
