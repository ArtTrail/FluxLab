using System.Globalization;
using FitsPhotometry.Core.Meter;

namespace FluxLab.Cli;

/// <summary>A user-facing CLI error: reported as {"ok":false,"error":...} with exit code 1,
/// rather than a stack trace.</summary>
internal sealed class CliError(string message) : Exception(message);

/// <summary>Parsed command-line options for an analyze run.</summary>
internal sealed class Options
{
    public string? File { get; private set; }
    public (double X, double Y)? TargetXy { get; private set; }
    public (double Ra, double Dec)? RaDec { get; private set; }
    public string? ProfilePath { get; private set; }
    public double? Gain { get; private set; }
    public double? FullWell { get; private set; }
    public double? ReadNoise { get; private set; }
    public double? TargetElectrons { get; private set; }
    public PlannerMode? PlannerMode { get; private set; }
    public double? Margin { get; private set; }
    public double? BestSeeing { get; private set; }
    public double? SafeFraction { get; private set; }
    public bool Pretty { get; private set; }
    /// <summary>#32: the --profile file's gain / ADU scale / full well win over the FITS header.</summary>
    public bool LockProfile { get; private set; }

    public static Options Parse(string[] args, int start)
    {
        var o = new Options();
        for (int i = start; i < args.Length; i++)
        {
            string a = args[i];
            switch (a)
            {
                case "--target": o.TargetXy = Pair(Next(args, ref i, a), a); break;
                case "--radec": o.RaDec = Pair(Next(args, ref i, a), a); break;
                case "--profile": o.ProfilePath = Next(args, ref i, a); break;
                case "--gain": o.Gain = Num(Next(args, ref i, a), a); break;
                case "--full-well": o.FullWell = Num(Next(args, ref i, a), a); break;
                case "--read-noise": o.ReadNoise = Num(Next(args, ref i, a), a); break;
                case "--target-electrons": o.TargetElectrons = Num(Next(args, ref i, a), a); break;
                case "--planner-mode": o.PlannerMode = Mode(Next(args, ref i, a)); break;
                case "--margin": o.Margin = Num(Next(args, ref i, a), a); break;
                case "--best-seeing": o.BestSeeing = Num(Next(args, ref i, a), a); break;
                case "--safe-fraction": o.SafeFraction = Num(Next(args, ref i, a), a); break;
                case "--pretty": o.Pretty = true; break;
                case "--lock-profile": o.LockProfile = true; break;
                default:
                    if (a.StartsWith('-')) throw new CliError($"Unknown option: {a}");
                    if (o.File is not null) throw new CliError($"Unexpected extra argument: {a}");
                    o.File = a;
                    break;
            }
        }
        if (o.LockProfile && o.ProfilePath is null)
            throw new CliError("--lock-profile needs --profile <file>.");
        if (o.TargetXy is not null && o.RaDec is not null)
            throw new CliError("Use only one of --target and --radec.");
        return o;
    }

    private static string Next(string[] args, ref int i, string flag)
        => ++i < args.Length ? args[i] : throw new CliError($"{flag} needs a value.");

    private static double Num(string s, string flag)
        => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v : throw new CliError($"{flag} expects a number, got '{s}'.");

    private static (double, double) Pair(string s, string flag)
    {
        var parts = s.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != 2) throw new CliError($"{flag} expects two comma-separated numbers (e.g. 2744.2,1827.4).");
        return (Num(parts[0], flag), Num(parts[1], flag));
    }

    private static PlannerMode Mode(string s) => s.ToLowerInvariant() switch
    {
        "margin" => FitsPhotometry.Core.Meter.PlannerMode.Margin,
        "bestseeing" or "best-seeing" or "best" => FitsPhotometry.Core.Meter.PlannerMode.BestSeeing,
        _ => throw new CliError($"--planner-mode expects 'margin' or 'bestseeing', got '{s}'."),
    };
}
