using System;
using System.Collections.Generic;
using System.Linq;
using FitsPhotometry.Core.Fits;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SimpleFitsViewer.Services;

/// <summary>
/// Resolves a target name to sky coordinates by querying, in order: AAVSO VSX (variable stars),
/// then the NASA Exoplanet Archive (host star or planet name), then SIMBAD (general objects, via
/// its identifier-alias table so any known alias works, not only the primary designation).
///
/// #35: identifiers with an owner go there first -- TOI-nnnn and TIC nnnn to the TESS Input
/// Catalog, "Gaia DR3 nnnn" to the Gaia archive -- and a typed RA/Dec needs no catalogue. The user
/// can also force one catalogue (<see cref="TargetCatalog"/>). ExoFOP-TESS also resolves most star
/// names, but it is not in the automatic name chain: it takes ~27 s to answer "not found"
/// (measured 2026-12-20; hits take 3-9 s), so every misspelt name would wait that long.
///
/// TIC positions come from MAST, NOT from ExoFOP's page. Measured 2026-12-20: ExoFOP (and the
/// Exoplanet Archive TOI table) show the TIC's RA_orig/Dec_orig, which are quoted at the epoch of
/// whichever catalogue supplied the star -- J2015.5 for Gaia DR2 stars, but Vega's is a 2MASS
/// position. MAST's TIC ra/dec are the same stars carried to J2000 by their proper motion: against
/// Gaia DR3 propagated back to J2000 they agree to 0.001" (HD 189733, TOI-4479) and 0.007" (RR Lyr).
///
/// Ported from VariLab's service of the same name rather than rewritten, so the hard-won details
/// come with it:
///
///  * VSX lives at vsx.aavso.org. The older www.aavso.org/vsx/... path 301s through a route that
///    trips Cloudflare's bot challenge for a plain HttpClient, and a User-Agent header alone does
///    not get past it.
///  * Every attempt, failure and success is written to the persistent diagnostics log, not only
///    surfaced as transient status text. VariLab learned this the hard way: when VSX silently
///    moved, every failure mode here (bad status, unexpected JSON shape, parse failure, exception)
///    was invisible after the fact, leaving a "not found" with nothing to explain it. Its source
///    carries the note "Never go back to a bare catch { return null; } here" -- that applies here
///    too.
///
/// Deliberately lives in the app rather than FitsPhotometry.Core: Core is meant to stay free of
/// network I/O so it can be referenced from other hosts without dragging HTTP along.
/// </summary>
public static class TargetResolverService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>For the #35 sources (ExoFOP, MAST), which are asked with a named client.</summary>
    private static readonly HttpClient HttpUa = CreateUaClient();
    private static HttpClient CreateUaClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(40) };   // ExoFOP's "not found" takes ~27 s
        h.DefaultRequestHeaders.UserAgent.ParseAdd($"FluxLab/{AppVersion.Version}");
        return h;
    }

    /// <summary>#35: which catalogue Find Target searches. Auto routes by the identifier's form.</summary>
    public enum TargetCatalog { Auto, Vsx, ExoplanetArchive, ExofopTess, Simbad, GaiaDr3 }

    /// <summary>Display names, in <see cref="TargetCatalog"/> order.</summary>
    public static readonly string[] CatalogNames =
        ["Auto", "AAVSO VSX", "NASA Exoplanet Archive", "ExoFOP-TESS (TOI / TIC)", "SIMBAD", "Gaia DR3 (source ID)"];

    /// <summary>The outcome of a lookup: the hit (or null) and, for the message, what was searched.</summary>
    public record ResolveAttempt(ResolveResult? Hit, string Tried);

    /// <summary>
    /// A resolved position, tagged with the reference epoch its coordinates are quoted at and its
    /// proper motion (mu_alpha*, mu_delta in mas/yr) where the source supplies one, so the caller
    /// can propagate it to the frame's own epoch.
    ///
    /// <paramref name="EpochJyear"/> is NOT the same for every source, and getting it wrong is
    /// worse than ignoring proper motion entirely. Measured, not assumed -- two independent checks
    /// on real data:
    ///
    ///  * Catalogue differencing. For HD 189733, NEA's dec is 3.880" from SIMBAD's; at its
    ///    pmdec of -250.2 mas/yr that is exactly 15.51 yr of motion. For TOI-4479 the same
    ///    comparison gives 15.50 yr. So SIMBAD's basic.ra/dec are J2000 and NEA's pscomppars
    ///    ra/dec are J2015.5 (Gaia DR2's reference epoch), on two independent stars.
    ///  * Residual against a real frame. Mapping NEA's TOI-4479 position through a plate-solved
    ///    frame's WCS (epoch 2026.693) and comparing to the star's measured centroid:
    ///        no PM correction        6.75 px (1.81")
    ///        assume J2000 epoch      8.86 px (2.37")  <-- WORSE than doing nothing
    ///        assume J2015.5 epoch    1.94 px (0.52")  <-- matches, at the plate-solve floor
    ///
    /// VSX names its own fields RA2000/Declination2000, so J2000 is explicit there.
    /// </summary>
    public record ResolveResult(
        double Ra, double Dec, string Source, string MatchedName,
        double EpochJyear, double? PmRaMasPerYr = null, double? PmDecMasPerYr = null,
        double? Mag = null, string? MagBand = null,    // #27: for the Gaia match's magnitude sanity check
        bool TypedPosition = false);                   // #35: entered as RA/Dec -- used exactly as typed

    public static async Task<ResolveAttempt> ResolveAsync(
        string name, TargetCatalog catalog = TargetCatalog.Auto,
        IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return new ResolveAttempt(null, "nothing");
        var q = TargetQuery.Parse(name);

        // A typed position needs no catalogue, whichever one is selected.
        if (q.Kind == TargetQueryKind.Coordinates)
        {
            DiagnosticsLog.Log($"[TargetResolver] '{q.Text}' read as a typed position RA={q.Ra:F6} Dec={q.Dec:F6}.");
            return new ResolveAttempt(new ResolveResult(q.Ra!.Value, q.Dec!.Value, "typed position", q.Text,
                                                        2000.0, TypedPosition: true), "typed position");
        }

        var steps = new List<(string Label, Func<Task<ResolveResult?>> Run)>();
        void Add(TargetCatalog c)
        {
            switch (c)
            {
                case TargetCatalog.Vsx: steps.Add(("AAVSO VSX", () => TryVsxAsync(q.Text, ct))); break;
                case TargetCatalog.ExoplanetArchive: steps.Add(("NASA Exoplanet Archive", () => TryNeaAsync(q.Text, ct))); break;
                case TargetCatalog.Simbad: steps.Add(("SIMBAD", () => TrySimbadAsync(q.Text, ct))); break;
                case TargetCatalog.ExofopTess: steps.Add(("ExoFOP-TESS / TIC", () => TryTessAsync(q, ct))); break;
                case TargetCatalog.GaiaDr3: steps.Add(("Gaia DR3", () => TryGaiaIdAsync(q, ct))); break;
            }
        }

        if (catalog != TargetCatalog.Auto)
        {
            if (catalog == TargetCatalog.GaiaDr3 && q.Kind != TargetQueryKind.GaiaDr3)
            {
                DiagnosticsLog.Log($"[TargetResolver] Gaia DR3 selected but '{q.Text}' is not a Gaia DR3 source ID.");
                return new ResolveAttempt(null, "Gaia DR3, which needs a source ID such as 'Gaia DR3 1841177820379504768'");
            }
            Add(catalog);
        }
        else
        {
            switch (q.Kind)
            {
                case TargetQueryKind.Toi:      // unconfirmed TOIs are only in the TESS lists
                    Add(TargetCatalog.ExofopTess); Add(TargetCatalog.ExoplanetArchive); Add(TargetCatalog.Simbad); break;
                case TargetQueryKind.Tic:
                    Add(TargetCatalog.ExofopTess); Add(TargetCatalog.Simbad); break;
                case TargetQueryKind.GaiaDr3:
                    Add(TargetCatalog.GaiaDr3); Add(TargetCatalog.Simbad); break;
                default:
                    Add(TargetCatalog.Vsx); Add(TargetCatalog.ExoplanetArchive); Add(TargetCatalog.Simbad); break;
            }
        }

        var tried = new List<string>();
        foreach (var (label, run) in steps)
        {
            progress?.Report(tried.Count == 0 ? $"Trying {label}…" : $"Not in {tried[^1]} — trying {label}…");
            tried.Add(label);
            var hit = await run();
            if (hit is not null) return new ResolveAttempt(hit, string.Join(", ", tried));
        }
        string list = tried.Count <= 1 ? string.Join("", tried)
                    : string.Join(", ", tried.Take(tried.Count - 1)) + " or " + tried[^1];
        DiagnosticsLog.Log($"[TargetResolver] '{q.Text}' not resolved by {list}.");
        return new ResolveAttempt(null, list);
    }

    // ---- #35: TESS Input Catalog (ExoFOP-TESS for the name, MAST for the J2000 position) ----

    private static async Task<ResolveResult?> TryTessAsync(TargetQuery q, CancellationToken ct)
    {
        long? tic = q.Kind == TargetQueryKind.Tic ? q.Id : await ExofopTicAsync(q.Text, ct);
        if (tic is null) return null;
        var hit = await MastTicAsync(tic.Value, ct, followDuplicate: true);
        if (hit is null) return null;
        string matched = q.Kind == TargetQueryKind.Tic ? $"TIC {tic}" : $"{q.Text} (TIC {tic})";
        string source = q.Kind == TargetQueryKind.Tic ? "TIC via MAST" : "ExoFOP-TESS, TIC via MAST";
        return hit with { MatchedName = matched, Source = source };
    }

    /// <summary>ExoFOP-TESS's target page resolves a TOI, TIC or star name to its TIC number. It
    /// answers HTTP 200 with plain text ("No TIC object found for ...") when it has none.</summary>
    private static async Task<long?> ExofopTicAsync(string name, CancellationToken ct)
    {
        string url = $"https://exofop.ipac.caltech.edu/tess/target.php?id={Uri.EscapeDataString(name)}&json";
        DiagnosticsLog.Log($"[TargetResolver] ExoFOP: requesting {url}");
        try
        {
            using var resp = await HttpUa.GetAsync(url, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                DiagnosticsLog.Log($"[TargetResolver] ExoFOP: '{name}' -> HTTP {(int)resp.StatusCode} {resp.StatusCode}");
                return null;
            }
            if (!body.TrimStart().StartsWith('{'))
            {
                DiagnosticsLog.Log($"[TargetResolver] ExoFOP: '{name}' -> no match. Reply: {Truncate(body.Trim())}");
                return null;
            }
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("basic_info", out var bi)
                && bi.TryGetProperty("tic_id", out var t)
                && long.TryParse(t.ValueKind == JsonValueKind.String ? t.GetString() : t.GetRawText(),
                                 NumberStyles.None, CultureInfo.InvariantCulture, out long tic))
            {
                DiagnosticsLog.Log($"[TargetResolver] ExoFOP: '{name}' -> TIC {tic}");
                return tic;
            }
            DiagnosticsLog.Log($"[TargetResolver] ExoFOP: '{name}' -> reply had no basic_info.tic_id. Raw: {Truncate(body)}");
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)   // an HttpClient timeout is a TaskCanceledException: log it and move on
        {
            DiagnosticsLog.Log($"[TargetResolver] ExoFOP: '{name}' -> threw {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>One TIC row from MAST. ra/dec are J2000 (see the class notes). A row flagged as a
    /// duplicate or split points at the row to use instead; that is followed once.</summary>
    private static async Task<ResolveResult?> MastTicAsync(long tic, CancellationToken ct, bool followDuplicate)
    {
        string request = "{\"service\":\"Mast.Catalogs.Filtered.Tic\",\"format\":\"json\",\"params\":{"
                       + "\"columns\":\"ID,ra,dec,pmRA,pmDEC,GAIAmag,Vmag,POSflag,disposition,duplicate_id\","
                       + $"\"filters\":[{{\"paramName\":\"ID\",\"values\":[\"{tic}\"]}}]}}}}";
        DiagnosticsLog.Log($"[TargetResolver] MAST TIC: requesting TIC {tic}");
        try
        {
            using var form = new FormUrlEncodedContent([new KeyValuePair<string, string>("request", request)]);
            using var resp = await HttpUa.PostAsync("https://mast.stsci.edu/api/v0/invoke", form, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                DiagnosticsLog.Log($"[TargetResolver] MAST TIC {tic}: HTTP {(int)resp.StatusCode} -- {Truncate(body)}");
                return null;
            }
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data)
                || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            {
                DiagnosticsLog.Log($"[TargetResolver] MAST TIC {tic}: no row. Raw: {Truncate(body)}");
                return null;
            }
            var row = data[0];
            string? disp = row.TryGetProperty("disposition", out var de) && de.ValueKind == JsonValueKind.String ? de.GetString() : null;
            if (!string.IsNullOrEmpty(disp))
            {
                long? dup = row.TryGetProperty("duplicate_id", out var di) && di.ValueKind == JsonValueKind.Number ? di.GetInt64()
                          : row.TryGetProperty("duplicate_id", out di) && di.ValueKind == JsonValueKind.String
                            && long.TryParse(di.GetString(), out long dl) ? dl : null;
                DiagnosticsLog.Log($"[TargetResolver] MAST TIC {tic}: disposition '{disp}', duplicate_id {(dup?.ToString() ?? "none")}.");
                if (followDuplicate && dup is long d2 && d2 != tic) return await MastTicAsync(d2, ct, followDuplicate: false);
            }
            if (Number(row, "ra") is not double ra || Number(row, "dec") is not double dec)
            {
                DiagnosticsLog.Log($"[TargetResolver] MAST TIC {tic}: row has no ra/dec. Raw: {Truncate(body)}");
                return null;
            }
            double? pmRa = Number(row, "pmRA"), pmDec = Number(row, "pmDEC");
            double? g = Number(row, "GAIAmag"), v = Number(row, "Vmag");
            string posflag = row.TryGetProperty("POSflag", out var pf) && pf.ValueKind == JsonValueKind.String ? pf.GetString() ?? "" : "";
            DiagnosticsLog.Log($"[TargetResolver] MAST TIC {tic}: RA={ra:F6} Dec={dec:F6} (J2000, POSflag {posflag}), "
                             + $"pm=({Fmt(pmRa)}, {Fmt(pmDec)}) mas/yr, G {Fmt(g)} V {Fmt(v)}");
            return new ResolveResult(ra, dec, "TIC via MAST", $"TIC {tic}", 2000.0, pmRa, pmDec,
                                     g ?? v, g is not null ? "G" : v is not null ? "V" : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)   // an HttpClient timeout is a TaskCanceledException: log it and move on
        {
            DiagnosticsLog.Log($"[TargetResolver] MAST TIC {tic}: threw {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    // ---- #35: Gaia DR3 by source ID ----

    private static async Task<ResolveResult?> TryGaiaIdAsync(TargetQuery q, CancellationToken ct)
    {
        if (q.Kind != TargetQueryKind.GaiaDr3 || q.Id is not long id) return null;
        var src = await GaiaProperMotionService.ByIdAsync(id, ct);
        if (src is null) return null;
        DiagnosticsLog.Log($"[TargetResolver] Gaia DR3 {id}: RA={src.Ra:F6} Dec={src.Dec:F6} (J{src.RefEpoch:F1}), "
                         + $"pm=({Fmt(src.PmRa)}, {Fmt(src.PmDec)}) mas/yr, G {Fmt(src.GMag)}");
        return new ResolveResult(src.Ra, src.Dec, "Gaia DR3", $"Gaia DR3 {id}", src.RefEpoch,
                                 src.PmRa, src.PmDec, src.GMag, "G");
    }

    private static async Task<ResolveResult?> TryVsxAsync(string name, CancellationToken ct)
    {
        string url = "https://vsx.aavso.org/index.php?view=api.object" +
                     $"&ident={Uri.EscapeDataString(name)}&format=json";
        DiagnosticsLog.Log($"[TargetResolver] VSX: requesting {url}");
        try
        {
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                DiagnosticsLog.Log($"[TargetResolver] VSX: '{name}' -> HTTP {(int)resp.StatusCode} {resp.StatusCode}");
                return null;
            }
            var json = await resp.Content.ReadAsStringAsync(ct);

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("VSXObject", out var obj) ||
                obj.ValueKind != JsonValueKind.Object)
            {
                DiagnosticsLog.Log($"[TargetResolver] VSX: '{name}' -> no match (empty VSXObject). Raw: {Truncate(json)}");
                return null;
            }
            if (!obj.TryGetProperty("RA2000", out var raEl) ||
                !obj.TryGetProperty("Declination2000", out var decEl))
            {
                DiagnosticsLog.Log($"[TargetResolver] VSX: '{name}' -> matched but missing RA2000/Declination2000. Raw: {Truncate(json)}");
                return null;
            }
            if (!double.TryParse(raEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var ra))
            {
                DiagnosticsLog.Log($"[TargetResolver] VSX: '{name}' -> RA2000 '{raEl.GetString()}' didn't parse as a number.");
                return null;
            }
            if (!double.TryParse(decEl.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var dec))
            {
                DiagnosticsLog.Log($"[TargetResolver] VSX: '{name}' -> Declination2000 '{decEl.GetString()}' didn't parse as a number.");
                return null;
            }

            string matched = obj.TryGetProperty("Name", out var nameEl) ? nameEl.GetString() ?? name : name;
            double? pmRa = StringNumber(obj, "ProperMotionRA");
            double? pmDec = StringNumber(obj, "ProperMotionDec");
            // MaxMag is quoted with its band, e.g. "12.27 V" -- take the number (brightest state).
            double? mag = obj.TryGetProperty("MaxMag", out var mm) && mm.ValueKind == JsonValueKind.String
                && double.TryParse((mm.GetString() ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(),
                                   NumberStyles.Float, CultureInfo.InvariantCulture, out var mv) ? mv : null;
            DiagnosticsLog.Log($"[TargetResolver] VSX: '{name}' -> resolved as '{matched}', "
                             + $"RA={ra:F6} Dec={dec:F6} (J2000), pm=({Fmt(pmRa)}, {Fmt(pmDec)}) mas/yr, max mag {Fmt(mag)}");
            return new ResolveResult(ra, dec, "VSX", matched, 2000.0, pmRa, pmDec, mag, "VSX max");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)   // an HttpClient timeout is a TaskCanceledException: log it and move on
        {
            DiagnosticsLog.Log($"[TargetResolver] VSX: '{name}' -> threw {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static async Task<ResolveResult?> TryNeaAsync(string name, CancellationToken ct)
    {
        string escaped = name.Replace("'", "''");
        string adql = "SELECT pl_name,hostname,ra,dec,sy_pmra,sy_pmdec,sy_gaiamag FROM pscomppars " +
                      $"WHERE hostname = '{escaped}' OR pl_name = '{escaped}'";
        string url = "https://exoplanetarchive.ipac.caltech.edu/TAP/sync?" +
                     $"query={Uri.EscapeDataString(adql)}&format=json";
        DiagnosticsLog.Log($"[TargetResolver] NEA: requesting {url}");
        try
        {
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                DiagnosticsLog.Log($"[TargetResolver] NEA: '{name}' -> HTTP {(int)resp.StatusCode} {resp.StatusCode}");
                return null;
            }
            var json = await resp.Content.ReadAsStringAsync(ct);

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                DiagnosticsLog.Log($"[TargetResolver] NEA: '{name}' -> no match. Raw: {Truncate(json)}");
                return null;
            }

            var first = doc.RootElement[0];
            double ra = first.GetProperty("ra").GetDouble();
            double dec = first.GetProperty("dec").GetDouble();
            string matched = first.TryGetProperty("pl_name", out var pn) ? pn.GetString() ?? name : name;
            double? pmRa = Number(first, "sy_pmra");
            double? pmDec = Number(first, "sy_pmdec");
            double? gmag = Number(first, "sy_gaiamag");
            DiagnosticsLog.Log($"[TargetResolver] NEA: '{name}' -> resolved as '{matched}', "
                             + $"RA={ra:F6} Dec={dec:F6} (J2015.5), pm=({Fmt(pmRa)}, {Fmt(pmDec)}) mas/yr, G {Fmt(gmag)}");
            return new ResolveResult(ra, dec, "NEA", matched, 2015.5, pmRa, pmDec, gmag, "G");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)   // an HttpClient timeout is a TaskCanceledException: log it and move on
        {
            DiagnosticsLog.Log($"[TargetResolver] NEA: '{name}' -> threw {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static async Task<ResolveResult?> TrySimbadAsync(string name, CancellationToken ct)
    {
        string escaped = name.Replace("'", "''");
        string adql = "SELECT basic.main_id, basic.ra, basic.dec, basic.pmra, basic.pmdec, allfluxes.G, allfluxes.V FROM basic " +
                      "JOIN ident ON ident.oidref = basic.oid " +
                      "LEFT JOIN allfluxes ON allfluxes.oidref = basic.oid " +
                      $"WHERE ident.id = '{escaped}'";
        string url = "https://simbad.u-strasbg.fr/simbad/sim-tap/sync?" +
                     $"request=doQuery&lang=adql&format=json&query={Uri.EscapeDataString(adql)}";
        DiagnosticsLog.Log($"[TargetResolver] SIMBAD: requesting {url}");
        try
        {
            using var resp = await Http.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode)
            {
                DiagnosticsLog.Log($"[TargetResolver] SIMBAD: '{name}' -> HTTP {(int)resp.StatusCode} {resp.StatusCode}");
                return null;
            }
            var json = await resp.Content.ReadAsStringAsync(ct);

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data) ||
                data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            {
                DiagnosticsLog.Log($"[TargetResolver] SIMBAD: '{name}' -> no match. Raw: {Truncate(json)}");
                return null;
            }

            var row = data[0];
            string matched = row[0].GetString() ?? name;
            double ra = row[1].GetDouble();
            double dec = row[2].GetDouble();
            // TAP nulls come back as JSON null, so these are only read when actually numeric.
            double? pmRa = row.GetArrayLength() > 3 && row[3].ValueKind == JsonValueKind.Number ? row[3].GetDouble() : null;
            double? pmDec = row.GetArrayLength() > 4 && row[4].ValueKind == JsonValueKind.Number ? row[4].GetDouble() : null;
            double? g = row.GetArrayLength() > 5 && row[5].ValueKind == JsonValueKind.Number ? row[5].GetDouble() : null;
            double? v = row.GetArrayLength() > 6 && row[6].ValueKind == JsonValueKind.Number ? row[6].GetDouble() : null;
            DiagnosticsLog.Log($"[TargetResolver] SIMBAD: '{name}' -> resolved as '{matched}', "
                             + $"RA={ra:F6} Dec={dec:F6} (J2000), pm=({Fmt(pmRa)}, {Fmt(pmDec)}) mas/yr, G {Fmt(g)} V {Fmt(v)}");
            return new ResolveResult(ra, dec, "SIMBAD", matched, 2000.0, pmRa, pmDec, g ?? v, g is not null ? "G" : v is not null ? "V" : null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)   // an HttpClient timeout is a TaskCanceledException: log it and move on
        {
            DiagnosticsLog.Log($"[TargetResolver] SIMBAD: '{name}' -> threw {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>A numeric JSON property, or null when absent or JSON null (a TAP null column).</summary>
    private static double? Number(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDouble() : null;

    /// <summary>A numeric value delivered as a JSON *string* -- VSX quotes every field, including
    /// its numbers -- or null when absent, empty, or unparseable.</summary>
    private static double? StringNumber(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
           && double.TryParse(el.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var d)
            ? d : null;

    private static string Fmt(double? v) => v is null ? "n/a" : v.Value.ToString("F3", CultureInfo.InvariantCulture);

    private static string Truncate(string s, int max = 300) => s.Length <= max ? s : s[..max] + "…";
}
