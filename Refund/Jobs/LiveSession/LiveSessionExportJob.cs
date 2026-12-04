using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Services.LiveSession;

namespace Refund.Jobs.LiveSession;

/// <summary>
/// Exports a live session's selection. The job writes it when it runs (DataManager runs it against the source session),
/// so running it again exports the session as it is then. It has no input edge: the session's job need not finish, since
/// it processes for as long as data arrives. The source session's job cannot be cleared or deleted while one of its
/// exports is queued or running.
/// </summary>
[GenerateReadOnly]
public abstract class LiveSessionExportJob : Job, ILocalJob
{
    protected LiveSessionExportJob() => PortsIn = new(new Dictionary<string, PortIn>());

    /// <summary>The job of the session this export comes from.</summary>
    [RelayProperty] public int SourceWarpJobId { get; set; }
    public override JobQueueType QueueType => JobQueueType.Local;
    public override int GpuCount => 0;
    public override string NameStdOut => Path.GetRelativePath(DirectoryPath, LifecycleFilePath);
    public override Type ExpandedViewType => null;

    /// <summary>The kind of session the export comes from, as messages name it ("Warp").</summary>
    protected abstract string SourceKind { get; }
    /// <summary>Whether <paramref name="job"/> is a session of the kind this export comes from.</summary>
    internal abstract bool IsSource(LiveSessionJob job);

    public override Dictionary<string, string> ValidateInputs() => Space?.FindJob(SourceWarpJobId) is LiveSessionJob source && IsSource(source)
        ? source.Status is JobStatus.Clearing or JobStatus.Deleted
            ? new() { [nameof(SourceWarpJobId)] = $"{SourceKind} session J{SourceWarpJobId} is being removed." }
            : new()
        : new() { [nameof(SourceWarpJobId)] = $"The {SourceKind} session this export comes from no longer exists." };

    /// <summary>The export needs its source session, so Relay runs it through the session (DataManager), not here.</summary>
    public void RunLocal(CancellationToken token) =>
        throw new InvalidOperationException($"A {SourceKind} export runs through its source session.");

    /// <summary>
    /// Writes <paramref name="session"/>'s selection as it is now into the job's folder. What the job records of it goes
    /// through <paramref name="record"/>, which updates the job, while the session still counts the export as running.
    /// </summary>
    internal abstract Task ExportAsync(ILiveSession session, Func<Action, Task> record, CancellationToken token);
}
