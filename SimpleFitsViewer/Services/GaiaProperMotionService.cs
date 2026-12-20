using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FitsPhotometry.Core.Fits;

namespace SimpleFitsViewer.Services;

/// <summary>
/// #27: a small Gaia DR3 cone around a resolved target, so Find Target can take the proper motion
/// from the target's own Gaia counterpart (VariLab #61 method) instead of only the naming
/// catalogue's, which VSX never supplies. ESA's archive first; NASA/IPAC IRSA (same DR3 columns,
/// table gaia_dr3_source) if ESA fails -- the same pair VariLab uses. Never throws: returns null
/// and logs to Diagnostics on failure, and Find Target falls back to the catalogue's own PM.
/// </summary>
public static class GaiaProperMotionService
{
    /// <summary>Cone radius. Gaia's 2016 position of a star differs from its J2000 catalogue
    /// position by 16 yr of motion, so 60" still finds stars moving up to 3.75"/yr -- all but a
    /// handful of the very nearest stars (which then fall back to the catalogue PM).</summary>
    public const double ConeRadiusArcsec = 60.0;

    private static readonly HttpClient Http = CreateHttp();
    private static HttpClient CreateHttp()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"FluxLab/{AppVersion.Version}");
        return h;
    }

    private static readonly (string Url, string Table)[] Endpoints =
    [
        ("https://gea.esac.esa.int/tap-server/tap/sync", "gaiadr3.gaia_source"),
        ("https://irsa.ipac.caltech.edu/TAP/sync", "gaia_dr3_source"),
    ];

    public static async Task<List<GaiaSource>?> ConeAsync(double ra, double dec, CancellationToken ct = default)
    {
        foreach (var (url, table) in Endpoints)
        {
            string host = new Uri(url).Host;
            string adql = string.Create(CultureInfo.InvariantCulture,
                $"SELECT source_id, ra, dec, pmra, pmdec, phot_g_mean_mag, ref_epoch FROM {table} "
              + $"WHERE 1=CONTAINS(POINT('ICRS', ra, dec), CIRCLE('ICRS', {ra:R}, {dec:R}, {ConeRadiusArcsec / 3600.0:R}))");
            try
            {
                var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["REQUEST"] = "doQuery", ["LANG"] = "ADQL", ["FORMAT"] = "csv", ["QUERY"] = adql,
                });
                using var resp = await Http.PostAsync(url, form, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    DiagnosticsLog.Log($"[Gaia] {host}: HTTP {(int)resp.StatusCode} -- {Trunc(body)}");
                    continue;
                }
                var list = ParseCsv(body);
                if (list is null)
                {
                    DiagnosticsLog.Log($"[Gaia] {host}: unexpected reply -- {Trunc(body)}");
                    continue;
                }
                DiagnosticsLog.Log($"[Gaia] {host}: {list.Count} source(s) within {ConeRadiusArcsec:0}\" of {ra:F5} {dec:F5}.");
                return list;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                DiagnosticsLog.Log($"[Gaia] {host}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>#35: one Gaia DR3 source by its source_id (ESA, then IRSA). Null if neither
    /// archive answers or the ID does not exist; logged either way.</summary>
    public static async Task<GaiaSource?> ByIdAsync(long sourceId, CancellationToken ct = default)
    {
        foreach (var (url, table) in Endpoints)
        {
            string host = new Uri(url).Host;
            string adql = string.Create(CultureInfo.InvariantCulture,
                $"SELECT source_id, ra, dec, pmra, pmdec, phot_g_mean_mag, ref_epoch FROM {table} WHERE source_id = {sourceId}");
            try
            {
                var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["REQUEST"] = "doQuery", ["LANG"] = "ADQL", ["FORMAT"] = "csv", ["QUERY"] = adql,
                });
                using var resp = await Http.PostAsync(url, form, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                {
                    DiagnosticsLog.Log($"[Gaia] {host}: HTTP {(int)resp.StatusCode} -- {Trunc(body)}");
                    continue;
                }
                var list = ParseCsv(body);
                if (list is null)
                {
                    DiagnosticsLog.Log($"[Gaia] {host}: unexpected reply -- {Trunc(body)}");
                    continue;
                }
                DiagnosticsLog.Log($"[Gaia] {host}: source_id {sourceId} -> {(list.Count == 0 ? "no such source" : "found")}.");
                return list.Count > 0 ? list[0] : null;     // a clean "no such ID" is an answer, not a failover
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                DiagnosticsLog.Log($"[Gaia] {host}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        return null;
    }

    /// <summary>CSV with a header row naming the columns; null if the header is not what was asked for.</summary>
    internal static List<GaiaSource>? ParseCsv(string csv)
    {
        var lines = csv.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;
        var head = lines[0].Split(',');
        int Col(string n) => Array.FindIndex(head, h => h.Trim().Trim('"').Equals(n, StringComparison.OrdinalIgnoreCase));
        int iId = Col("source_id"), iRa = Col("ra"), iDec = Col("dec"), iPmRa = Col("pmra"),
            iPmDec = Col("pmdec"), iG = Col("phot_g_mean_mag"), iEp = Col("ref_epoch");
        if (iRa < 0 || iDec < 0 || iPmRa < 0 || iPmDec < 0) return null;

        var list = new List<GaiaSource>();
        for (int k = 1; k < lines.Length; k++)
        {
            var f = lines[k].Split(',');
            double? D(int i) => i >= 0 && i < f.Length && double.TryParse(f[i].Trim().Trim('"'),
                NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
            if (D(iRa) is not double r || D(iDec) is not double d) continue;
            long id = iId >= 0 && long.TryParse(f[iId].Trim().Trim('"'), out var l) ? l : 0;
            list.Add(new GaiaSource(id, r, d, D(iPmRa), D(iPmDec), D(iG), D(iEp) ?? 2016.0));
        }
        return list;
    }

    private static string Trunc(string s) => s.Length <= 300 ? s : s[..300] + "…";
}
