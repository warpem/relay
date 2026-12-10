using Refund.DataModel.ReadOnly;
using Refund.JobResources;

namespace Refund.Jobs.Ts.Reconstruction.Denoising;

/// <summary>
/// Shows the denoised tomograms, with the statistics of the tilt series they were reconstructed from.
/// </summary>
public class DenoisingExpandedView : TomogramSetExpandedView
{
    private ReadOnlyDenoising _job;

    protected override bool Accepts(ReadOnlyJob job)
    {
        _job = job as ReadOnlyDenoising;
        return _job != null;
    }

    protected override string OutputPortName => Denoising.PortOutTomogramSet;

    protected override string ProcessedItemsJson => _job.ResProcessedItemsJson;

    protected override IEnumerable<string> DeselectedTomograms => _job.DeselectedTomograms;

    protected override string ToVolumePath(TomogramSet tomogramSet, string itemPath) =>
        tomogramSet.ToTomogramDenoisedPath(itemPath);

    protected override bool UseJsViewer => false;
}
