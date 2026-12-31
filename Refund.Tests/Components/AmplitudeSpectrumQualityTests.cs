using System.Text.Json;
using Refund.Components.FourierSpace;
using Warp;
using Warp.Tools;

namespace Refund.Tests.Components;

public class AmplitudeSpectrumQualityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay-ctf-quality-" + Guid.NewGuid().ToString("N"));

    public AmplitudeSpectrumQualityTests() => Directory.CreateDirectory(_root);

    private static float2[] Spectrum() => Enumerable.Range(0, 32).Select(i => new float2(i / 64f, 1 + i % 3)).ToArray();
    private static float2[] Quality(float correlation) => Enumerable.Range(0, 32)
        .Select(i => new float2(i / 64f, i == 0 ? float.NaN : correlation)).ToArray();

    [Fact]
    public void MovieChart_PreservesSmallAmplitudesAndMissingBinsAcrossInterop()
    {
        string path = Path.Combine(_root, "weak.mrc");
        var spectrum = Spectrum();
        spectrum[9].Y = .00123456f;
        spectrum[10].Y = -.000321f;
        spectrum[11].Y = float.NaN;
        new Movie(path)
        {
            PS1D = spectrum,
            SimulatedScale = new Cubic1D([new float2(0, .002f), new float2(.5f, .002f)]),
            CTF = new CTF { PixelSize = 1, Defocus = .7m },
            OptionsCTF = new ProcessingOptionsMovieCTF { PixelSize = 1, Window = 512 }
        }.SaveMeta();

        var result = AmplitudeSpectrumViewer.GetWarpSeries(new Movie(path), 8, 2);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
        var measured = json.RootElement.GetProperty("experimentalValues");
        Assert.Equal(.00123456f, measured[9].GetSingle());
        Assert.Equal(-.000321f, measured[10].GetSingle());
        Assert.Equal(JsonValueKind.Null, measured[11].ValueKind);
        Assert.Equal(-.000321f, result.MinNormalized);
        float fitted = new Movie(path).Simulated1D[9].Y;
        Assert.InRange(fitted, float.Epsilon, .0021f);
        Assert.Equal(fitted, json.RootElement.GetProperty("simulatedValues")[9].GetSingle());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MovieView_UsesSavedQualityAndSupportsLegacyMetadata(bool hasQuality)
    {
        string path = Path.Combine(_root, "movie.mrc");
        var movie = new Movie(path)
        {
            PS1D = Spectrum(),
            CTF = new CTF { PixelSize = 1 },
            OptionsCTF = new ProcessingOptionsMovieCTF { PixelSize = 1, Window = 512 },
            CTFSpecimenThicknessAngstrom = hasQuality ? 1456.75M : 0,
            CTFQuality = hasQuality ? Quality(-0.3f) : null
        };
        movie.SaveMeta();

        var result = AmplitudeSpectrumViewer.GetWarpSeries(new Movie(path), 8, 2);
        Assert.Equal(hasQuality ? 1456.75M : (decimal?)null, result.SpecimenThicknessAngstrom);
        if (hasQuality)
        {
            Assert.Null(result.QualityValues[0]);
            Assert.Equal(-0.3f, result.QualityValues[1]);
            // Unsupported bins must cross JS interop as null, never NaN or a fake zero correlation.
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("QualityValues")[0].ValueKind);
        }
        else Assert.Empty(result.QualityValues);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TiltView_UsesSelectedTiltQualityInsteadOfGlobalCurve(bool hasSecondTiltQuality)
    {
        string path = Path.Combine(_root, "series.tomostar");
        File.WriteAllText(path, "data_\nloop_\n_wrpMovieName #1\n_wrpAngleTilt #2\n_wrpDose #3\na.mrc -30 1\nb.mrc 30 2\n");
        var series = new TiltSeries(path)
        {
            CTF = new CTF { PixelSize = 1 },
            OptionsCTF = new ProcessingOptionsMovieCTF { PixelSize = 1, Window = 512 },
            CTFSpecimenThicknessAngstrom = 2468.5M,
            CTFQuality = Quality(0.95f)
        };
        for (int tilt = 0; tilt < 2; tilt++)
        {
            series.TiltPS1D.Add(Spectrum());
            series.TiltSimulatedScale.Add(new Cubic1D([new float2(0, 1), new float2(0.5f, 1)]));
        }
        series.TiltCTFQuality.Add(Quality(0.7f));
        if (hasSecondTiltQuality) series.TiltCTFQuality.Add(Quality(-0.4f));
        series.SaveMeta();
        var loaded = new TiltSeries(path);

        Assert.Equal(0.7f, AmplitudeSpectrumViewer.GetTiltWarpSeries(loaded, 0, 8, 2).QualityValues[1]);
        var result = AmplitudeSpectrumViewer.GetTiltWarpSeries(loaded, 1, 8, 2);
        Assert.Equal(2468.5M, result.SpecimenThicknessAngstrom);
        if (hasSecondTiltQuality)
        {
            Assert.Null(result.QualityValues[0]);
            Assert.Equal(-0.4f, result.QualityValues[1]);
        }
        else Assert.Empty(result.QualityValues);
    }

    // After the CTF range changes, a fit not yet redone is still shown: with the range it used, as its 2D spectrum is.
    [Fact]
    public void MovieView_ShowsTheRangeTheFitUsed()
    {
        string path = Path.Combine(_root, "ranged.mrc");
        // Fit 30-4 Å at 1 Å/px; the spectrum peaks inside 20-3 Å but outside 30-4 Å.
        var spectrum = Enumerable.Range(0, 32).Select(i => new float2(i / 64f, i is > 16 and <= 21 ? 50 : 1 + i % 3)).ToArray();
        new Movie(path)
        {
            PS1D = spectrum,
            CTF = new CTF { PixelSize = 1 },
            OptionsCTF = new ProcessingOptionsMovieCTF { PixelSize = 1, Window = 512, RangeMin = 2 / 30m, RangeMax = 2 / 4m },
        }.SaveMeta();

        var result = AmplitudeSpectrumViewer.GetWarpSeries(new Movie(path), 20, 3);
        Assert.Equal(((int)(64 * (2 / 30.0) / 2), (int)(64 * .5 / 2)), (result.MinRange, result.MaxRange));
        Assert.True(result.MaxNormalized < 50, $"{result.MaxNormalized}");
    }

    [Fact]
    public void TiltView_ShowsTheRangeTheFitUsed()
    {
        string path = Path.Combine(_root, "ranged.tomostar");
        File.WriteAllText(path, "data_\nloop_\n_wrpMovieName #1\n_wrpAngleTilt #2\n_wrpDose #3\na.mrc -30 1\n");
        var series = new TiltSeries(path)
        {
            CTF = new CTF { PixelSize = 1 },
            OptionsCTF = new ProcessingOptionsMovieCTF { PixelSize = 1, Window = 512, RangeMin = 2 / 30m, RangeMax = 2 / 4m },
        };
        series.TiltPS1D.Add(Spectrum());
        series.TiltSimulatedScale.Add(new Cubic1D([new float2(0, 1), new float2(0.5f, 1)]));
        series.SaveMeta();

        var result = AmplitudeSpectrumViewer.GetTiltWarpSeries(new TiltSeries(path), 0, 20, 3);
        Assert.Equal(((int)(64 * (2 / 30.0) / 2), (int)(64 * .5 / 2)), (result.MinRange, result.MaxRange));
    }

    // Warp's full spectrum can stop short of Nyquist: the fit band, the axis and the fitted curve follow each bin's frequency.
    [Fact]
    public void TiltView_PlacesASpectrumThatStopsShortOfNyquist()
    {
        string path = Path.Combine(_root, "short.tomostar");
        File.WriteAllText(path, "data_\nloop_\n_wrpMovieName #1\n_wrpAngleTilt #2\n_wrpDose #3\na.mrc -30 1\n");
        var scale = new Cubic1D([new float2(0, 1), new float2(0.5f, 1)]);
        var series = new TiltSeries(path)
        {
            CTF = new CTF { PixelSize = 1, Defocus = 1.5m },
            OptionsCTF = new ProcessingOptionsMovieCTF { PixelSize = 1, Window = 512, RangeMin = 2 / 8m, RangeMax = 2 / 4m },
        };
        series.TiltPS1D.Add(Spectrum()[..20]);
        series.TiltSimulatedScale.Add(scale);
        series.SaveMeta();

        var result = AmplitudeSpectrumViewer.GetTiltWarpSeries(new TiltSeries(path), 0, 8, 4);
        Assert.Equal(32, result.NyquistBins);
        Assert.Equal((8, 16), (result.MinRange, result.MaxRange));
        Assert.Equal(20, result.SimulatedValues.Length);
        var full = Movie.FittedProfile(series.GetTiltCTF(0), Spectrum(), scale);
        for (int bin = 0; bin < 20; bin++)
            Assert.Equal(full[bin].Y, result.SimulatedValues[bin]!.Value, 1e-6f);
    }

    public void Dispose() => Directory.Delete(_root, true);
}
