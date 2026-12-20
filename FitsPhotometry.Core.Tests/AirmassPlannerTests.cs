using System;
using FitsPhotometry.Core.Meter;

namespace FitsPhotometry.Core.Tests;

/// <summary>#34: airmass change over the imaging run in the Exposure Planner.</summary>
public class AirmassPlannerTests
{
    // GJ 3470 R frame, 2026-12-15 (DATE-AVG 06:36:51.93 UT), site from its SITELAT/SITELONG.
    // Reference values from astropy AltAz (no refraction): alt 54.238 deg at the frame; highest
    // 69.261 deg (sec z 1.0693) at 08:47:52 UT; 46.93 deg at 11:36:52 UT.
    private const double Ra = 119.7743, Dec = 15.3914, Lat = 36.056, Lon = -95.716;
    private static readonly DateTime Frame = new(2026, 12, 15, 6, 36, 51, 930, DateTimeKind.Utc);

    [Fact]
    public void Altitude_MatchesAstropy()
    {
        Assert.InRange(AirmassModel.AltitudeDeg(Ra, Dec, Lat, Lon, Frame), 54.238 - 0.02, 54.238 + 0.02);
        Assert.InRange(AirmassModel.AltitudeDeg(Ra, Dec, Lat, Lon, Frame.AddHours(5)), 46.930 - 0.02, 46.930 + 0.02);
    }

    [Fact]
    public void Run_FindsTheMeridianCrossing()
    {
        var run = AirmassModel.Run(Ra, Dec, Lat, Lon, Frame, Frame.AddHours(5), 0.14, "default for R")!;
        Assert.InRange(run.X0, 1.229, 1.235);            // sec z 1.2324; Kasten-Young is a hair lower
        Assert.InRange(run.XMin, 1.066, 1.071);
        Assert.InRange((run.XMinUtc - new DateTime(2026, 12, 15, 8, 47, 52, DateTimeKind.Utc)).TotalMinutes, -3, 3);
        Assert.InRange(run.XMax, 1.36, 1.38);              // setting at the end: alt 46.93, sec z 1.369
        // Peak rise ≈ (1.232/1.069)^1.2 = 1.186 from seeing, 10^(0.4·0.14·0.163) = 1.021 from extinction.
        Assert.InRange(run.SeeingFactor, 1.17, 1.20);
        Assert.InRange(run.ExtinctionFactor, 1.015, 1.025);
    }

    [Fact]
    public void Run_AfterTheMeridian_AddsNothing()
    {
        var after = new DateTime(2026, 12, 15, 9, 30, 0, DateTimeKind.Utc);
        var run = AirmassModel.Run(Ra, Dec, Lat, Lon, after, after.AddHours(2), 0.14, "k")!;
        Assert.Equal(run.X0, run.XMin, 6);
        Assert.Equal(1.0, run.SeeingFactor * run.ExtinctionFactor, 9);
        Assert.True(run.SignalAtXMaxFactor < 1.0);
    }

    [Fact]
    public void MarginMode_MultipliesTheAirmassFactor()
    {
        var run = AirmassModel.Run(Ra, Dec, Lat, Lon, Frame, Frame.AddHours(5), 0.14, "default for R")!;
        // peak 5000 e- over sky 1000, full well 15000, 30 s.
        var without = ExposurePlanner.Compute(5000, 1000, 50000, 15000, 30, PlannerMode.Margin, 1.5, 2.0, null, 0.7);
        var with = ExposurePlanner.Compute(5000, 1000, 50000, 15000, 30, PlannerMode.Margin, 1.5, 2.0, null, 0.7,
                                            run, null, TimeSpan.FromHours(-6), 100_000);
        Assert.Equal(1.5, without.AppliedMargin, 9);
        Assert.Equal(1.5 * run.SeeingFactor * run.ExtinctionFactor, with.AppliedMargin, 9);
        Assert.True(with.RecommendedSeconds < without.RecommendedSeconds);
        Assert.Contains("Airmass 1.23 -> 1.07 at 02:4", with.Detail);   // 08:4x UT shown as local (UT-6)
        Assert.Contains("highest airmass", with.Detail);
        Assert.Contains("not included", without.Detail);
    }

    [Fact]
    public void SettingTarget_WarnsOnlyWhenTheRunTakesItBelowTarget()
    {
        var after = new DateTime(2026, 12, 15, 9, 30, 0, DateTimeKind.Utc);
        var run = AirmassModel.Run(Ra, Dec, Lat, Lon, after, after.AddHours(6), 0.30, "k")!;   // sets to high airmass
        double sky = 1000, peak = 3000;
        // 100,500 e- now: just over a 100,000 target, under it by the end.
        var r = ExposurePlanner.Compute(peak, sky, 100_500, 60000, 30, PlannerMode.Margin, 1.5, 2.0, null, 0.7,
                                         run, null, null, 100_000);
        Assert.Contains("drops below your 100,000 e- target", r.Detail);
        // Already short of target in this frame: no warning (the Exposure Meter says so).
        var r2 = ExposurePlanner.Compute(peak, sky, 50_000, 60000, 30, PlannerMode.Margin, 1.5, 2.0, null, 0.7,
                                          run, null, null, 100_000);
        Assert.DoesNotContain("drops below", r2.Detail);
    }

    [Fact]
    public void BestSeeingMode_ScalesBestSeeingToTheLowestAirmass()
    {
        var run = AirmassModel.Run(Ra, Dec, Lat, Lon, Frame, Frame.AddHours(5), 0.14, "k")!;
        // Gaussian FWHM 8 px: peak signal = flux·0.882542/64.
        double flux = 64000, signal = flux * 0.882542 / 64.0, sky = 500;
        var r = ExposurePlanner.Compute(sky + signal, sky, flux, 50000, 30, PlannerMode.BestSeeing, 1.5,
                                         1.0, 0.25, 0.7, run);
        double fwhmBest = 1.0 * Math.Pow(run.XMin, 0.6) / 0.25;
        double expected = Math.Pow(8.0 / fwhmBest, 2) * run.ExtinctionFactor;
        Assert.Equal(expected, r.AppliedMargin, 6);
    }

    [Theory]
    [InlineData("4h", 240)]
    [InlineData("4.5 h", 270)]
    [InlineData("90m", 90)]
    [InlineData("3h30m", 210)]
    [InlineData("2 hrs", 120)]
    public void ParseRunEnd_Durations(string text, double minutes)
    {
        var end = AirmassModel.ParseRunEnd(text, Frame, TimeSpan.FromHours(-6))!.Value;
        Assert.Equal(minutes, (end - Frame).TotalMinutes, 6);
    }

    [Fact]
    public void ParseRunEnd_ClockTime_IsTheNextOneInLocalTime()
    {
        // Frame at 00:36:52 local (UT-6): "05:30" is the same morning -> 11:30 UT.
        var end = AirmassModel.ParseRunEnd("05:30", Frame, TimeSpan.FromHours(-6))!.Value;
        Assert.Equal(new DateTime(2026, 12, 15, 11, 30, 0, DateTimeKind.Utc), end);
        // "00:10" has already passed -> next night.
        var next = AirmassModel.ParseRunEnd("00:10", Frame, TimeSpan.FromHours(-6))!.Value;
        Assert.Equal(new DateTime(2026, 12, 16, 6, 10, 0, DateTimeKind.Utc), next);
        Assert.Null(AirmassModel.ParseRunEnd("soon", Frame, TimeSpan.Zero));
    }

    [Theory]
    [InlineData("R", 0.14)]
    [InlineData("V", 0.20)]
    [InlineData("SG", 0.23)]
    [InlineData("SI", 0.09)]
    [InlineData("L", 0.20)]
    public void DefaultExtinction_ByFilter(string filter, double k) =>
        Assert.Equal(k, AirmassModel.DefaultExtinction(filter).K, 6);
}
