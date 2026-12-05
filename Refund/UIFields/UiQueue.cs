namespace Refund.UIFields;

/// <summary>
/// Field attribute for a cluster queue selector. Stores a queue ID (int).
/// Renders as a dropdown populated directly from DataManager.ClusterQueues
/// (the view injects DataManager). A value of -1 means "none / local mode".
/// </summary>
public class UiQueue : UiFieldBase
{
    public override Type ViewType => typeof(UiQueueView);

    /// <summary>
    /// When false, the dropdown omits the "Local (no pool)" entry, so a real cluster queue must be
    /// chosen. Used for pool-queue pickers that are only shown once a boolean toggle has already
    /// enabled pooling — selecting "Local" there would be contradictory.
    /// </summary>
    public bool IncludeLocal = true;

    /// <summary>The text of the -1 entry, e.g. what the setting falls back to without a queue of its own.</summary>
    public string LocalText = "Local (no pool)";

    /// <summary>Offers only the queues Warp workers run on (external GPU queues), as live sessions need.</summary>
    public bool WarpWorkerQueuesOnly;

    /// <summary>
    /// Creates a new queue picker field.
    /// </summary>
    /// <param name="label">Display label in the UI.</param>
    /// <param name="helpText">Optional tooltip text.</param>
    public UiQueue(string label, string helpText = "")
        : base("", label, helpText)
    {
    }
}
