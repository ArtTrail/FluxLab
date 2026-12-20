using FitsPhotometry.Core.Fits;

namespace FitsPhotometry.Core.Tests;

/// <summary>#35: Find Target identifier recognition.</summary>
public class TargetQueryTests
{
    [Theory]
    [InlineData("TOI-4479", "TOI-4479", 4479)]
    [InlineData("toi 4479.01", "TOI-4479.01", 4479)]
    [InlineData("TOI4479", "TOI-4479", 4479)]
    public void Toi(string text, string norm, long prefix)
    {
        var q = TargetQuery.Parse(text);
        Assert.Equal(TargetQueryKind.Toi, q.Kind);
        Assert.Equal(norm, q.Text);
        Assert.Equal(prefix, q.Id);
    }

    [Theory]
    [InlineData("TIC 126606859", 126606859)]
    [InlineData("tic-126606859", 126606859)]
    [InlineData("TIC126606859", 126606859)]
    public void Tic(string text, long id)
    {
        var q = TargetQuery.Parse(text);
        Assert.Equal(TargetQueryKind.Tic, q.Kind);
        Assert.Equal(id, q.Id);
        Assert.Equal($"TIC {id}", q.Text);
    }

    [Theory]
    [InlineData("Gaia DR3 1841177820379504768")]
    [InlineData("gaia edr3 1841177820379504768")]
    [InlineData("GaiaDR3 1841177820379504768")]
    public void GaiaDr3(string text)
    {
        var q = TargetQuery.Parse(text);
        Assert.Equal(TargetQueryKind.GaiaDr3, q.Kind);
        Assert.Equal(1841177820379504768L, q.Id);
    }

    [Theory]
    [InlineData("316.0969 +24.6537", 316.0969, 24.6537)]
    [InlineData("316.0969, -24.6537", 316.0969, -24.6537)]
    [InlineData("21 04 23.25 +24 39 13.2", 316.096875, 24.653666667)]
    [InlineData("21:04:23.25 +24:39:13.2", 316.096875, 24.653666667)]
    [InlineData("21h04m23.25s +24d39m13.2s", 316.096875, 24.653666667)]
    [InlineData("21h04m23.25s +24°39'13.2\"", 316.096875, 24.653666667)]
    [InlineData("05 35 17.3 -05 23 28", 83.82208333, -5.39111111)]
    [InlineData("12 00 00 -00 30 00", 180.0, -0.5)]               // "-00" keeps its sign
    public void Coordinates(string text, double ra, double dec)
    {
        var q = TargetQuery.Parse(text);
        Assert.Equal(TargetQueryKind.Coordinates, q.Kind);
        Assert.Equal(ra, q.Ra!.Value, 5);
        Assert.Equal(dec, q.Dec!.Value, 5);
    }

    [Theory]
    [InlineData("HD 189733")]
    [InlineData("M 13")]
    [InlineData("RR Lyr")]
    [InlineData("V* RR Lyr")]
    [InlineData("GJ 3470")]
    [InlineData("WASP-12")]
    [InlineData("126606859")]          // a bare number is not a position
    [InlineData("HD 1234 5678")]       // two numbers, but with letters among them
    [InlineData("400 10")]             // RA out of range
    [InlineData("10 95")]              // Dec out of range
    [InlineData("25 00 00 +10 00 00")] // RA hours out of range
    [InlineData("10 61 00 +10 00 00")] // minutes >= 60
    [InlineData("TOI-")]
    public void Names(string text) =>
        Assert.Equal(TargetQueryKind.Name, TargetQuery.Parse(text).Kind);
}
