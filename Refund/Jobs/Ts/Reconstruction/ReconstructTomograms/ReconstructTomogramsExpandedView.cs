using Refund.DataModel.ReadOnly;
using Refund.JobResources;

namespace Refund.Jobs.Ts.Reconstruction.ReconstructTomograms;

/// <summary>
/// Shows the reconstructed tomograms, preferring the deconvolved version where there is one.
/// </summary>
public class ReconstructTomogramsExpandedView : TomogramSetExpandedView
{
    private ReadOnlyReconstructTomograms _job;

    protected override bool Accepts(ReadOnlyJob job)
    {
        _job = job as ReadOnlyReconstructTomograms;
        return _job != null;
    }

    protected override string OutputPortName => ReconstructTomograms.PortOutTomogramSet;

    protected override string ProcessedItemsJson => _job.ResProcessedItemsJson;

    protected override IEnumerable<string> DeselectedTomograms => _job.DeselectedTomograms;

    protected override string ToVolumePath(TomogramSet tomogramSet, string itemPath)
    {
        if (tomogramSet.HasDeconvolution && tomogramSet.HasDeconvTomograms)
        {
            string deconvPath = tomogramSet.ToTomogramDeconvPath(itemPath);
            if (File.Exists(deconvPath))
                return deconvPath;
        }

        return tomogramSet.ToTomogramPath(itemPath);
    }
}
