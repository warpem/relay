using System.Reflection;
using Refund.DataModel;
using Refund.JobResources;
using Refund.Jobs.Common.Import.ImportMap;
using Refund.Jobs.Common.Import.ImportMask;
using Refund.Jobs.Refinement.Classes3D.BeamClass3D;
using Refund.Jobs.Refinement.Refinement3D.BeamRefine3D;
using Refund.UIFields;
using Warp;
using Warp.Tools;

namespace Refund.Tests.Jobs;

[Collection("JobRegistry")]
public sealed class SymmetryValidationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "relay symmetry " + Guid.NewGuid().ToString("N"));

    public SymmetryValidationTests() => JobRegistry.EnsurePopulated();

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public void EveryVisibleSymmetryFieldRejectsNonsense()
    {
        var missed = new List<string>();
        var rejected = new List<string>();
        int checkedFields = 0;

        foreach (var (type, fields) in Job.TypeUiFields)
        {
            var symmetryFields = fields.Where(f => f.Value is UiSymmetry).Select(f => f.Key).ToList();
            if (symmetryFields.Count == 0 || type.IsAbstract || type.GetConstructor(Type.EmptyTypes) == null)
                continue;

            var job = (Job)Activator.CreateInstance(type)!;
            job.Id = 1;
            job.Space = new Space { RootDirectory = _root };
            foreach (PropertyInfo property in symmetryFields.Where(p => p.CanWrite))
            {
                if (!Job.IsPropertyVisible(type, property, job.AsReadOnly()))
                    continue;
                property.SetValue(job, "X7");
                checkedFields++;
                if (!job.ValidateInputs().ContainsKey(property.Name))
                    missed.Add($"{type.Name}.{property.Name}");
                // Values saved in existing projects must stay valid for every tool.
                foreach (string valid in new[] { "C1", "c2", "D7", "O", "I", "I1", "I4" })
                {
                    property.SetValue(job, valid);
                    if (job.ValidateInputs().ContainsKey(property.Name))
                        rejected.Add($"{type.Name}.{property.Name}={valid}");
                }
                property.SetValue(job, "C1");
            }
        }

        Assert.True(checkedFields > 5, $"only {checkedFields} symmetry fields found");
        Assert.True(missed.Count == 0, "Accepted X7: " + string.Join(", ", missed));
        Assert.True(rejected.Count == 0, "Rejected valid groups: " + string.Join(", ", rejected));
    }

    [Fact]
    public void BeamAcceptsOneGroupOrOnePerClass()
    {
        var job = new BeamClass3D { Id = 1, Space = new Space { RootDirectory = _root }, ClassCount = 3 };

        job.Symmetry = "c1, D2 ,O";
        Assert.DoesNotContain(nameof(job.Symmetry), job.ValidateInputs().Keys);
        job.Symmetry = "C1,D2";
        Assert.Contains("3 classes", job.ValidateInputs()[nameof(job.Symmetry)]);
        job.Symmetry = "D3h";
        Assert.Contains("proper point group", job.ValidateInputs()[nameof(job.Symmetry)]);
        job.Symmetry = "";
        Assert.Contains(nameof(job.Symmetry), job.ValidateInputs().Keys);

        var refine = new BeamRefine3D { Id = 2, Space = new Space { RootDirectory = _root }, Symmetry = "C1,D2" };
        Assert.Equal("Use a single point group.", refine.ValidateInputs()[nameof(refine.Symmetry)]);
    }

    [Fact]
    public void ImportMapRejectsFilesThatAreNotMrcMaps()
    {
        Directory.CreateDirectory(_root);
        string text = Path.Combine(_root, "notes.mrc");
        File.WriteAllText(text, "not a map");
        var job = new ImportMap { Id = 1, Space = new Space { RootDirectory = _root }, FilePath = text };
        Assert.StartsWith("Not a complete MRC map", job.ValidateInputs()[nameof(job.FilePath)]);

        string map = Path.Combine(_root, "map.mrc");
        using (var image = new Image(new float[8 * 8 * 8], new int3(8, 8, 8))) image.WriteMRC(map, 1.5f, true);
        job.FilePath = map;
        Assert.DoesNotContain(nameof(job.FilePath), job.ValidateInputs().Keys);

        long complete = new FileInfo(map).Length;
        using (var stream = File.OpenWrite(map)) stream.SetLength(complete + 512);
        Assert.DoesNotContain(nameof(job.FilePath), job.ValidateInputs().Keys);
        using (var stream = File.OpenWrite(map)) stream.SetLength(complete - 4);
        Assert.StartsWith("Not a complete MRC map", job.ValidateInputs()[nameof(job.FilePath)]);
    }

    [Fact]
    public void ImportMaskRejectsFilesThatAreNotMrcMaps()
    {
        Directory.CreateDirectory(_root);
        var job = new ImportMask { Id = 1, Space = new Space { RootDirectory = _root }, FilePath = "" };
        Assert.Contains(nameof(job.FilePath), job.ValidateInputs().Keys);

        string text = Path.Combine(_root, "mask-notes.mrc");
        File.WriteAllText(text, "not a map");
        job.FilePath = text;
        Assert.StartsWith("Not a complete MRC map", job.ValidateInputs()[nameof(job.FilePath)]);

        string mask = Path.Combine(_root, "mask.mrc");
        using (var image = new Image(new float[8 * 8 * 8], new int3(8, 8, 8))) image.WriteMRC(mask, 1.5f, true);
        job.FilePath = mask;
        Assert.DoesNotContain(nameof(job.FilePath), job.ValidateInputs().Keys);
    }
}
