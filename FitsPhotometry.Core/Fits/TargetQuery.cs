using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace FitsPhotometry.Core.Fits;

/// <summary>What kind of identifier the user typed into Find Target (#35).</summary>
public enum TargetQueryKind { Name, Toi, Tic, GaiaDr3, Coordinates }

/// <summary>
/// #35: classifies the Find Target text so it can go straight to the catalogue that owns that kind
/// of identifier -- TESS Objects of Interest and TIC numbers to the TESS Input Catalog, Gaia DR3
/// source IDs to the Gaia archive, typed coordinates to no catalogue at all -- while anything else
/// keeps the general name chain. No network here: Core stays free of I/O.
/// </summary>
public sealed record TargetQuery(TargetQueryKind Kind, string Text, long? Id = null,
                                 double? Ra = null, double? Dec = null)
{
    private static readonly Regex ToiRx = new(@"^TOI[\s\-_]*(\d+)(\.\d{1,2})?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex TicRx = new(@"^TIC[\s\-_]*(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // DR3 and EDR3 share source IDs.
    private static readonly Regex GaiaRx = new(@"^Gaia[\s\-_]*E?DR3[\s\-_]*(\d+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // Only digits, signs, separators and the h/m/s/d/degree/minute/second marks may appear in a
    // typed position; anything else ("V* RR Lyr", "TOI-4479") is a name. Names built only from
    // those letters ("HD 189733", "M 13") still fail below: they leave one number, not two or six,
    // and a two-number form must carry no h/m/s/d marks.
    private static readonly Regex CoordCharsRx = new(@"^[\d\s\.\+\-:,hmsd°'""′″]+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static TargetQuery Parse(string text)
    {
        string t = (text ?? "").Trim();
        Match m;
        if ((m = ToiRx.Match(t)).Success)
            return new TargetQuery(TargetQueryKind.Toi, "TOI-" + m.Groups[1].Value + m.Groups[2].Value,
                                   long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        if ((m = TicRx.Match(t)).Success && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long tic))
            return new TargetQuery(TargetQueryKind.Tic, "TIC " + tic, tic);
        if ((m = GaiaRx.Match(t)).Success && long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long gid))
            return new TargetQuery(TargetQueryKind.GaiaDr3, "Gaia DR3 " + gid, gid);
        if (TryParseCoordinates(t, out double ra, out double dec))
            return new TargetQuery(TargetQueryKind.Coordinates, t, null, ra, dec);
        return new TargetQuery(TargetQueryKind.Name, t);
    }

    /// <summary>
    /// A typed position: two numbers are decimal degrees ("316.0969 +24.6537"); six are sexagesimal
    /// with RA in hours ("21 04 23.25 +24 39 13.2", "21:04:23.25 +24:39:13.2",
    /// "21h04m23.25s +24d39m13.2s"). RA 0-360 deg / 0-24 h, Dec -90..+90, minutes and seconds under 60.
    /// </summary>
    public static bool TryParseCoordinates(string text, out double raDeg, out double decDeg)
    {
        raDeg = decDeg = 0;
        string t = (text ?? "").Trim();
        if (t.Length == 0 || !CoordCharsRx.IsMatch(t)) return false;
        bool marked = Regex.IsMatch(t, @"[:hmsd°'""′″]", RegexOptions.IgnoreCase);
        string spaced = Regex.Replace(t, @"[:hmsd°'""′″,]", " ", RegexOptions.IgnoreCase);
        // A sign always starts a new token ("+24", "-05"), even when typed against the RA.
        spaced = Regex.Replace(spaced, @"(?<=\d)([+\-])", " $1");
        var tok = spaced.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        static bool Num(string s, out double v) =>
            double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);

        if (tok.Length == 2 && !marked)
        {
            if (!Num(tok[0], out double r) || !Num(tok[1], out double d)) return false;
            if (r < 0 || r >= 360 || d < -90 || d > 90 || tok[0].StartsWith('-')) return false;
            raDeg = r; decDeg = d;
            return true;
        }
        if (tok.Length == 6)
        {
            var v = new double[6];
            for (int i = 0; i < 6; i++) if (!Num(tok[i], out v[i])) return false;
            for (int i = 1; i < 6; i++)
                if (i != 3 && (tok[i].StartsWith('-') || tok[i].StartsWith('+'))) return false;
            if (tok[0].StartsWith('-') || tok[0].StartsWith('+')) return false;
            if (v[1] >= 60 || v[2] >= 60 || v[4] >= 60 || v[5] >= 60) return false;
            double raH = v[0] + v[1] / 60 + v[2] / 3600;
            bool south = tok[3].StartsWith('-');
            double decAbs = Math.Abs(v[3]) + v[4] / 60 + v[5] / 3600;
            if (raH >= 24 || decAbs > 90) return false;
            raDeg = raH * 15.0; decDeg = south ? -decAbs : decAbs;
            return true;
        }
        return false;
    }
}
