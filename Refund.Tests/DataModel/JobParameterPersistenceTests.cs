using System.Reflection;
using System.Text.Json.Nodes;
using Refund.DataModel;
using Refund.Jobs.M.Refine;
using Refund.Jobs.Ts.Alignment.PeakAlign;
using Refund.UIFields;
using Xunit;

namespace Refund.Tests.DataModel;

[Collection("JobRegistry")]
public class JobParameterPersistenceTests
{
    // Motion2D and CTF2D predate the persisted parameter set; none of their fitting parameters are saved.
    private static readonly HashSet<string> UnpersistedTypes = ["Motion2D", "CTF2D"];

    // Views onto saved properties: ZeroTiltMode reads and writes AutoZeroTilt.
    private static readonly HashSet<string> DerivedParameters = ["ImportDataSetTs.ZeroTiltMode"];

    [Fact]
    public void EveryEditableJobParameter_IsSavedWithTheJob()
    {
        JobRegistry.EnsurePopulated();

        var unsaved = Job.Types.Values
            .Where(type => !UnpersistedTypes.Contains(type.Name))
            .SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                                    .Where(p => p.CanWrite &&
                                                p.GetCustomAttributes<UiFieldBase>().Any() &&
                                                !p.IsDefined(typeof(RelayProperty)))
                                    .Select(p => $"{type.Name}.{p.Name}"))
            .Where(name => !DerivedParameters.Contains(name))
            .Order()
            .ToList();

        Assert.True(unsaved.Count == 0, "Not saved: " + string.Join(", ", unsaved));
    }

    [Fact]
    public void NonDefaultBooleans_SurviveSaveAndLoad()
    {
        JobRegistry.EnsurePopulated();
        var node = new JsonObject();
        new PeakAlign { OptimizePoses = false }.WriteToJson(node);
        var peakAlign = new PeakAlign();
        peakAlign.ReadFromJson(node);

        node = new JsonObject();
        new Refine { RefineVolumeWarp = true, CtfZernike4 = true }.WriteToJson(node);
        var refine = new Refine();
        refine.ReadFromJson(node);

        Assert.False(peakAlign.OptimizePoses);
        Assert.True(refine.RefineVolumeWarp);
        Assert.True(refine.CtfZernike4);
    }
}
