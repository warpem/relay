namespace Refund.Jobs.Ts.Reconstruction;

/// <summary>
/// A job whose expanded view lets the user deselect some of its tomograms.
/// The deselection doesn't change the job's output; it is exported as a tomogram selection job.
/// </summary>
public interface ITomogramSelection
{
    /// <summary>Names of the deselected tomograms. Empty means all are selected.</summary>
    HashSet<string> DeselectedTomograms { get; }
}
