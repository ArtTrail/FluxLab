using System.Collections.Generic;
using FitsPhotometry.Core.Fits;

namespace FitsPhotometry.Core.Tests;

/// <summary>#27: Gaia DR3 counterpart of a catalogue target, for Find Target's proper motion.</summary>
public class GaiaTargetMatchTests
{
    // Real Gaia DR3 rows within 60" of GJ 3470's VSX J2000 position (ESA archive, 2026-12-19).
    private static readonly List<GaiaSource> Gj3470Field =
    [
        new(654687121970338048, 119.7868600508393, 15.3949188587062, -7.435157544787549, -2.4365638350866003, 20.546484),
        new(654686984533464320, 119.7748371910469, 15.38231135451409, null, null, 21.048368),
        new(654687087612682368, 119.77674852158071, 15.383631995185507, null, null, 20.931793),
        new(654687847820172800, 119.77266343360652, 15.391520585947898, null, null, 21.382542),
        new(654686984533457536, 119.77209403897469, 15.378732025751154, -3.497243888003731, -9.032626101422245, 20.888607),
        new(654686984531375744, 119.76531794755071, 15.37730602016909, -4.101564952181734, -2.414396179966814, 18.913523),
        new(654687847820642560, 119.77347532185622, 15.39120115360942, -185.7063619241512, -56.99404074674392, 11.360213),
        new(654687087610597376, 119.7860090646989, 15.390155365579757, -2.233002011903878, -2.1654183014022723, 20.142353),
    ];
    private const double VsxRa = 119.774330, VsxDec = 15.391440;   // VSX RA2000/Declination2000

    [Fact]
    public void Gj3470_MatchesTheHighPmStar_AtTheCatalogueEpoch()
    {
        var m = GaiaTargetMatch.Match(Gj3470Field, VsxRa, VsxDec, 2000.0, catalogueMag: 12.33);
        Assert.NotNull(m);
        Assert.Equal(654687847820642560, m!.Value.Source.SourceId);
        Assert.True(m.Value.SepArcsec < 0.5, $"sep {m.Value.SepArcsec}");

        // Its Gaia PM moves the J2000 position ~5.2" by late 2026 -- the ~20 px the issue reports
        // on the C11 + ASI183MM (0.258"/px).
        var (ra, dec) = Astrometry.ApplyProperMotion(VsxRa, VsxDec, m.Value.Source.PmRa!.Value, m.Value.Source.PmDec!.Value, 2000.0, 2026.954);
        double shift = GaiaTargetMatch.SeparationArcsec(VsxRa, VsxDec, ra, dec);
        Assert.InRange(shift, 5.0, 5.4);
    }

    /// <summary>The VariLab HD 189733 trap: a faint star sitting closer to the J2000 position than
    /// the high-PM target does at Gaia's 2016 epoch. Matching at the catalogue epoch picks the target.</summary>
    [Fact]
    public void FaintStarNearTheOldPosition_DoesNotBeatTheHighPmTarget()
    {
        const double ra = 300.0, dec = 22.7;
        // Target: moves -250 mas/yr in dec, so at 2016 it sits 4.0" south of its J2000 position.
        var target = new GaiaSource(1, ra, dec - 4.0 / 3600, 0, -250, 7.4);
        var faint = new GaiaSource(2, ra, dec - 3.6 / 3600, 0, 0, 19.2);
        var m = GaiaTargetMatch.Match([faint, target], ra, dec, 2000.0);
        Assert.Equal(1, m!.Value.Source.SourceId);
        Assert.True(m.Value.SepArcsec < 0.1);
    }

    [Fact]
    public void MagnitudeCheck_SkipsAStarTooFaintForTheCatalogue()
    {
        var near = new GaiaSource(1, 10.0, 10.0, 0, 0, 18.0);
        var right = new GaiaSource(2, 10.0 + 8.0 / 3600, 10.0, 0, 0, 10.1);
        Assert.Equal(1, GaiaTargetMatch.Match([near, right], 10.0, 10.0, 2016.0)!.Value.Source.SourceId);
        Assert.Equal(2, GaiaTargetMatch.Match([near, right], 10.0, 10.0, 2016.0, catalogueMag: 10.5)!.Value.Source.SourceId);
    }

    [Fact]
    public void NothingWithin30Arcsec_GivesNoMatch()
    {
        var far = new GaiaSource(1, 10.0 + 40.0 / 3600, 10.0, 0, 0, 10.0);
        Assert.Null(GaiaTargetMatch.Match([far], 10.0, 10.0, 2016.0));
    }
}
