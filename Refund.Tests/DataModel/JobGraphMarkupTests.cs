using System.Reflection;
using System.Text.Json.Nodes;
using Refund.Configuration;
using Refund.DataModel;
using Refund.DataModel.ReadOnly;
using Refund.Jobs.Common.Import.ImportMap;
using Refund.Jobs.Refinement.Masks.CreateMask;
using Refund.Services.Core.DataManager;
using Refund.Services.Core.Repositories;

namespace Refund.Tests.DataModel;

[Collection("JobRegistry")]
public sealed class JobGraphMarkupTests
{
    [Fact]
    public async Task PastingIntoAnotherSpaceKeepsParametersConnectionsBetweenCopiesAndNames()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (source, mask) = await fixture.CreateChainAsync(fixture.View);
        var otherView = await fixture.CreateSpaceViewAsync();

        string text = await fixture.Manager.CopyJobMarkup([source, mask]);
        var (created, plan) = await fixture.Manager.CreateJobsFromMarkup(fixture.User, otherView, JobGraphMarkup.Parse(text));

        Assert.Empty(plan.Warnings);
        var pastedSource = created.Single(j => j.TypeGuid == source.TypeGuid);
        var pastedMask = created.Single(j => j.TypeGuid == mask.TypeGuid);
        Assert.Equal(otherView.Space.Id, pastedMask.Space.Id);
        Assert.Equal("/data/map.mrc", Mutable<ImportMap>(pastedSource).FilePath);
        Assert.Equal(1.234M, Mutable<ImportMap>(pastedSource).PixelSize);
        Assert.Equal(11, Mutable<CreateMask>(pastedMask).ExtendMaskBy);
        Assert.Equal(source.Alias, pastedSource.Alias);
        Assert.Equal(mask.Alias, pastedMask.Alias);
        Assert.All(created, j => Assert.Equal(JobStatus.Building, j.Status));
        Assert.Equal(pastedSource.Id, Assert.Single(pastedMask.GetParents()).Id);
    }

    [Fact]
    public async Task ParentsOutsideTheCopyReconnectOnlyInTheSourceSpace()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (source, mask) = await fixture.CreateChainAsync(fixture.View);
        var markup = JobGraphMarkup.Parse(await fixture.Manager.CopyJobMarkup([mask]));

        var (sameSpace, samePlan) = await fixture.Manager.CreateJobsFromMarkup(fixture.User, fixture.View, markup);
        var clone = Assert.Single(sameSpace);
        Assert.Empty(samePlan.Warnings);
        Assert.Equal(source.Id, Assert.Single(clone.GetParents()).Id);
        Assert.Equal($"Clone of {mask.Alias}", clone.Alias);

        var otherView = await fixture.CreateSpaceViewAsync();
        var (otherSpace, otherPlan) = await fixture.Manager.CreateJobsFromMarkup(fixture.User, otherView, markup);
        Assert.Empty(Assert.Single(otherSpace).GetParents());
        Assert.Contains("another space", Assert.Single(otherPlan.Warnings));
    }

    [Fact]
    public async Task MatchingSpaceNumbersFromAnotherInstallationDoNotReconnect()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (_, mask) = await fixture.CreateChainAsync(fixture.View);
        var root = JsonNode.Parse(await fixture.Manager.CopyJobMarkup([mask]))!;
        root["Origin"]!["SpaceKey"] = "0000000000000000";

        var (created, plan) = await fixture.Manager.CreateJobsFromMarkup(
            fixture.User, fixture.View, JobGraphMarkup.Parse(root.ToJsonString()));

        Assert.Empty(Assert.Single(created).GetParents());
        Assert.Contains("another space", Assert.Single(plan.Warnings));
    }

    [Fact]
    public async Task DeletedParentIsReportedAndLeftUnconnected()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (source, mask) = await fixture.CreateChainAsync(fixture.View);
        var markup = JobGraphMarkup.Parse(await fixture.Manager.CopyJobMarkup([mask]));
        await fixture.Manager.DeleteJob(fixture.User, mask);
        await fixture.Manager.DeleteJob(fixture.User, source);

        var plan = await fixture.Manager.PlanJobMarkupPaste(fixture.Space, markup);

        Assert.True(plan.CanCreate);
        Assert.Empty(plan.ExternalEdges);
        Assert.Contains("no longer exists", Assert.Single(plan.Warnings));
    }

    [Fact]
    public async Task MarkupCarriesNoRunStateEvenWhenEditedIn()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (source, _) = await fixture.CreateChainAsync(fixture.View);
        var root = JsonNode.Parse(await fixture.Manager.CopyJobMarkup([source]))!;
        var job = root["Jobs"]![0]!["Job"]!.AsObject();
        Assert.False(job.ContainsKey("Status"));
        Assert.False(job.ContainsKey("Events"));
        Assert.False(job.ContainsKey("UpdateDate"));

        job["Status"] = nameof(JobStatus.Finished);
        job["HasRunToCompletion"] = true;
        var (created, _) = await fixture.Manager.CreateJobsFromMarkup(
            fixture.User, fixture.View, JobGraphMarkup.Parse(root.ToJsonString()));

        var pasted = Assert.Single(created);
        Assert.Equal(JobStatus.Building, pasted.Status);
        Assert.False(Mutable<ImportMap>(pasted).HasRunToCompletion);
    }

    [Fact]
    public async Task UnknownJobTypeBlocksTheWholePaste()
    {
        await using var fixture = await Fixture.CreateAsync();
        var (source, mask) = await fixture.CreateChainAsync(fixture.View);
        var root = JsonNode.Parse(await fixture.Manager.CopyJobMarkup([source, mask]))!;
        root["Jobs"]![1]!["Type"] = "00000000-0000-0000-0000-000000000000, Retired job";
        var markup = JobGraphMarkup.Parse(root.ToJsonString());
        int jobCount = fixture.Space.Jobs.Count;

        var plan = await fixture.Manager.PlanJobMarkupPaste(fixture.Space, markup);
        Assert.False(plan.CanCreate);
        Assert.Contains("Retired job", Assert.Single(plan.Errors));
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Manager.CreateJobsFromMarkup(fixture.User, fixture.View, markup));
        Assert.Equal(jobCount, fixture.Space.Jobs.Count);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"Format\": \"something-else\"}")]
    [InlineData("{\"Format\": \"relay-job-graph\", \"Version\": 99, \"Jobs\": []}")]
    public void TextThatIsNotUsableMarkupIsRejected(string text)
    {
        JobRegistry.EnsurePopulated();
        Assert.Throws<FormatException>(() => JobGraphMarkup.Parse(text));
    }

    private static T Mutable<T>(ReadOnlyJob job) where T : Job =>
        (T)typeof(ReadOnlyJob).GetProperty("Mutable", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(job)!;

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _directory = Path.Combine(Path.GetTempPath(), "relay-markup-" + Guid.NewGuid());
        public DataManager Manager { get; }
        public ReadOnlyUser User { get; private set; } = null!;
        public ReadOnlyProject Project { get; private set; } = null!;
        public ReadOnlySpace Space { get; private set; } = null!;
        public ReadOnlyView View { get; private set; } = null!;

        private Fixture()
        {
            Directory.CreateDirectory(_directory);
            Manager = new DataManager(new RelayConfiguration
            {
                UsersPath = Path.Combine(_directory, "users.json"),
                ProjectsPath = Path.Combine(_directory, "projects.json"),
                QueuesPath = Path.Combine(_directory, "queues.json")
            });
        }

        public static async Task<Fixture> CreateAsync()
        {
            JobRegistry.EnsurePopulated();
            var fixture = new Fixture();
            try
            {
                fixture.User = await fixture.Manager.CreateUser(new User { Name = "Markup test" });
                fixture.Project = await fixture.Manager.CreateProject(fixture.User);
                fixture.View = await fixture.CreateSpaceViewAsync();
                fixture.Space = fixture.View.Space;
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async Task<ReadOnlyView> CreateSpaceViewAsync()
        {
            string root = Path.Combine(_directory, "space-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var space = await Manager.CreateSpace(User, Project, new Space { RootDirectory = root });
            return await Manager.CreateView(User, space);
        }

        /// <summary>An import with known parameters feeding a mask job with a non-default extension.</summary>
        public async Task<(ReadOnlyJob Source, ReadOnlyJob Mask)> CreateChainAsync(ReadOnlyView view)
        {
            var source = await Manager.CreateJob(User, view, new ImportMap().TypeGuid,
                new ImportMap { Alias = "Reference", FilePath = "/data/map.mrc", PixelSize = 1.234M });
            var mask = await Manager.CreateJob(User, view, new CreateMask().TypeGuid,
                new CreateMask { Alias = "Tight mask", ExtendMaskBy = 11 });
            await Manager.CreateEdge(view.Space, source.PortsOut[ImportMap.PortOutMap], mask.PortsIn[CreateMask.PortInMap]);
            return (source, mask);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Manager.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                Field<DataRepository>(Manager, "_dataRepository").Dispose();
                Field<UserRepository>(Manager, "_userRepository").Dispose();
                Directory.Delete(_directory, recursive: true);
            }
        }

        private static T Field<T>(object target, string name) =>
            (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;
    }
}
