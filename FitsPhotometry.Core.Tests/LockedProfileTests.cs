using System.Collections.Generic;
using FitsPhotometry.Core.Camera;
using FitsPhotometry.Core.Fits;

namespace FitsPhotometry.Core.Tests;

/// <summary>#32: a locked profile's values survive a header that disagrees.</summary>
public class LockedProfileTests
{
    private static FitsHeader Hdr(double egain) => new(new List<FitsCard>
    {
        new() { Keyword = "BITPIX", Value = "16" },
        new() { Keyword = "EGAIN", Value = egain.ToString("R") },
    });

    [Fact]
    public void HeaderEgain_DoesNotOverrideLockedGainOrScale()
    {
        var p = new CameraProfile();
        CameraProfileResolver.ApplyLockedProfile(p, 3.62, 16, 15000, Hdr(0.226), "locked profile 'ASI183'", 3.1);
        Assert.Equal(3.1, p.ReadNoiseElectrons);

        Assert.Equal(3.62, p.GainEPerAdu);
        Assert.Equal(16, p.AduScale);
        Assert.Equal(15000, p.FullWellElectrons);
        Assert.Equal("locked profile 'ASI183'", p.GainSource);
        Assert.Equal("locked profile 'ASI183'", p.AduScaleSource);
        Assert.Equal("locked profile 'ASI183'", p.FullWellSource);
    }

    [Fact]
    public void LockedProfileWithoutFullWell_DerivesItPerFrame()
    {
        var p = new CameraProfile { FullWellElectrons = 99999, FullWellSource = "manual entry" };   // stale from an earlier frame
        CameraProfileResolver.ApplyLockedProfile(p, 3.62, 16, null, Hdr(1.0), "locked");

        // (2^16 - 1) / 16 * 3.62
        Assert.Equal(65535.0 / 16 * 3.62, p.FullWellElectrons!.Value, 6);
        Assert.StartsWith("derived", p.FullWellSource);
    }

    [Fact]
    public void Unlocked_HeaderEgainStillWins()
    {
        var p = new CameraProfile { GainEPerAdu = 3.62, GainSource = "manual entry" };
        CameraProfileResolver.ResolveGain(p, Hdr(0.226));
        Assert.Equal(0.226, p.GainEPerAdu);
    }
}
