using System.Globalization;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Refinement.Heterogeneity.BeamPca3D;
using Refund.Jobs.Refinement.Heterogeneity.Pca3DSelect;
using Refund.Utils;

namespace Refund.Services.Core.DataManager;

public partial class DataManager
{
    /// <summary>
    /// Reads a pca3d job's summary.json again when its results were collected before Relay read their latent layout
    /// (<see cref="BeamPca3D.NeedsResultsRead"/>), and records what it read as an internal result update. Returns
    /// whether it updated the job; false when there was nothing to read (current results, or the summary is gone:
    /// the explorer then reports the missing files itself).
    /// </summary>
    public async Task<bool> ReadPca3DResultsAgain(ReadOnlyUser user, ReadOnlyBeamPca3D job)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(job);
        if (!job.NeedsResultsRead)
            return false;
        long stamp = job.ResultStamp;
        // Outside the lock: on a shared filesystem a read can take a while.
        var read = await Task.Run(() =>
        {
            try
            {
                return BeamPca3D.ReadResults(job.SummaryPath, job.DensityPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                return null;
            }
        }).ConfigureAwait(false);
        if (read is not { } results)
            return false;
        bool updated = false;
        await UpdateJob(user, job, mutable =>
        {
            // Only the results that summary belongs to.
            if (mutable is BeamPca3D pca && pca.ResultStamp == stamp)
                updated = pca.ApplyResultsRead(results.Summary, results.Density);
        });
        return updated;
    }

    /// <summary>
    /// Creates a <see cref="Pca3DSelect"/> job for a selection made in a pca3d result's explorer, connects it to the
    /// result's Model output (job and edge in one space change, in the result's view and folder) and queues it locally.
    /// The selection, its pose mode, the layout's sites and sign characters, the counts the explorer showed and the
    /// result's stamp and file fingerprints are frozen into the job; it refuses to export once the results changed,
    /// and fails when its own counts differ.
    /// </summary>
    /// <exception cref="InvalidOperationException">The request is invalid, or the results are unfinished or changed;
    /// the message is for the user.</exception>
    /// <remarks>A queueing failure propagates; the job then stays, unqueued, with its edge, and can be queued by hand.</remarks>
    public async Task<ReadOnlyJob> ExportPca3DSelection(ReadOnlyUser user, ReadOnlyBeamPca3D job,
        Pca3DExportRequest request, ReadOnlyView preferredView = null)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(job);
        if (request == null)
            throw new InvalidOperationException("The export request is empty.");
        // Results collected before Relay read their layout: read it first, so the request is checked against it.
        await ReadPca3DResultsAgain(user, job).ConfigureAwait(false);
        Pca3DLatentLayout loaded;
        try
        {
            loaded = BeamPca3D.ResultLayout(job.ResultGenerators, job.LatentSites, job.ResultFormat, job.SymmetryMatrices,
                job.ClosureRank, job.ClosureGram, job.ResultSymmetry);
        }
        catch (InvalidDataException ex)
        {
            throw new InvalidOperationException($"The PCA 3D results' symmetry cannot be read: {ex.Message}");
        }
        Pca3DSelect.ValidateRequest(request, loaded);

        // Outside the lock: on a shared filesystem a stat can take a while.
        var (embedding, particles) = await Task.Run(() =>
        {
            try
            {
                return (Pca3DFileFingerprint.Of(job.EmbeddingPath), Pca3DFileFingerprint.Of(job.ParticlesPath));
            }
            catch (FileNotFoundException)
            {
                throw new InvalidOperationException("The PCA 3D results were removed. Run the job again to explore new results.");
            }
        }).ConfigureAwait(false);

        ReadOnlyJob created = null, parent = null;
        ReadOnlyEdge edge = null;
        ReadOnlyView view = null;
        await ExecuteSpaceChange(job.Space, () =>
        {
            var actor = ResolveUser(user.Id);
            var space = ResolveSpace(job.Space.Project.Id, job.Space.Id);
            var original = space.FindJob(job.Id) as BeamPca3D
                ?? throw new InvalidOperationException("The PCA 3D job no longer exists.");
            if (original.Status != JobStatus.Finished || !original.HasResults)
                throw new InvalidOperationException("Export needs the finished results.");
            if (original.ResultStamp.ToString(CultureInfo.InvariantCulture) != request.ResultStamp)
                throw new InvalidOperationException("The results changed since the explorer loaded them. Reopen the job to explore the new results.");
            // Checked once more under the lock, against the layout the job is frozen with.
            Pca3DLatentLayout layout;
            try
            {
                layout = original.ResultLayout();
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidOperationException($"The PCA 3D results' symmetry cannot be read: {ex.Message}");
            }
            string alias = Pca3DSelect.ValidateRequest(request, layout);
            int K = original.ResultGenerators;
            if (request.Sites is { } sites && Math.Max(1, sites) != layout.Sites)
                throw new InvalidOperationException("The results changed since the explorer loaded them. Reopen the job to explore the new results.");

            var target = (preferredView != null ? space.FindView(preferredView.Id) : null) is { } preferred &&
                         preferred.Jobs.Any(item => item.Id == original.Id)
                ? preferred
                : space.Views.FirstOrDefault(candidate => candidate.Jobs.Any(item => item.Id == original.Id))
                  ?? space.Views.FirstOrDefault()
                  ?? throw new InvalidOperationException("The PCA 3D job's space has no view for its export.");
            var template = new Pca3DSelect
            {
                Selection = request.Selection,
                ComponentCount = K,
                Sites = layout.Sites,
                Poses = layout.Sites > 1 ? request.Poses : Pca3DSelect.PosesOriginal,
                Characters = layout.Sites > 1 ? layout.Characters.ToArray().Select(c => (int)c).ToArray() : [],
                SourceResultStamp = original.ResultStamp,
                EmbeddingFingerprint = embedding,
                ParticlesFingerprint = particles,
                ShownCounts = request.Counts,
                Alias = alias,
            };
            var export = (Pca3DSelect)_dataRepository.CreateJob(actor, space, target, Pca3DSelect.GuidString, template);
            if (target.FindFolderContainingJob(original.Id) is { } folder)
                target.MoveJobToFolder(export, folder);
            var connection = _dataRepository.CreateEdge(space, original.PortsOut[BeamPca3D.PortOutModel],
                export.PortsIn[Pca3DSelect.PortInModel]);

            created = export.AsReadOnly();
            parent = original.AsReadOnly();
            edge = connection.AsReadOnly();
            view = target.AsReadOnly();
            return Task.CompletedTask;
        });

        int projectId = job.Space.Project.Id, spaceId = job.Space.Id;
        await JobCreated.InvokeHierarchy(created, GroupName.JobHierarchy(projectId, spaceId, null));
        await EdgeCreated.InvokeHierarchy(edge, GroupName.EdgeHierarchy(projectId, spaceId, null));
        await JobUpdated.InvokeHierarchy(parent, GroupName.JobHierarchy(projectId, spaceId, parent.Id));
        await JobUpdated.InvokeHierarchy(created, GroupName.JobHierarchy(projectId, spaceId, created.Id));
        await ViewUpdated.InvokeHierarchy(view, GroupName.ViewHierarchy(projectId, spaceId, view.Id));
        await QueueLocalJob(user, created);
        return created;
    }
}
