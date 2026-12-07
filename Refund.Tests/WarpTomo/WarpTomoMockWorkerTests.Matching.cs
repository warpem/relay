using System.Collections.Concurrent;
using System.IO.Compression;
using Refund.Services;
using Refund.Services.LiveSession;
using Refund.Services.WarpTomo;
using Warp;
using Warp.Tools;
using Warp.Workers;
using Warp.Workers.Queue;

namespace Refund.Tests.WarpTomo;

// Template matching on the Heavy lane's mock worker, the template from each source, and the picks' histograms and score bounds.
public sealed partial class WarpTomoMockWorkerTests
{
    const string TemplateFile = "template/blob.mrc";

    static WarpTomoTemplateMatching FileTemplate(string path = TemplateFile) =>
        new() { Enabled = true, TemplateSource = WarpTomoTemplateSource.File, TemplatePath = path, DiameterAngstrom = 40 };
    /// <summary>The picks' depth axis: the tomogram's 640 Å, whole unbinned 1 Å pixels.</summary>
    const float MatchDepthAngstrom = 640;
    // The mock places a blob every 320 Å: about 50 picks per tomogram.
    static WarpTomoSettings Matching(WarpTomoSettings s, WarpTomoTemplateMatching tm, bool miss = false)
    {
        var known = Known(s, 84, WarpTomoHandedness.NotFlipped);
        return known with
        {
            Import = known.Import with { TomogramXPx = 1600, TomogramYPx = 1600, TomogramZPx = 640 },
            Reconstruction = new() { PixelSizeAngstrom = 8 }, Denoising = new() { Enabled = false },
            MissAlignment = new() { Enabled = miss }, TemplateMatching = tm
        };
    }

    /// <summary>A synthetic 16×16×<paramref name="depth"/> template: a blob off centre along X, so its mirror image differs from it.</summary>
    static void WriteTemplate(string path, float pixelAngstrom, float shift = 2, int depth = 16)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        const int n = 16;
        var slices = Enumerable.Range(0, depth).Select(z => Enumerable.Range(0, n * n).Select(i =>
        {
            float x = i % n - 7.5f - shift, y = i / n - 7.5f, d = z - (depth - 1) / 2f;
            return MathF.Exp(-(x * x + y * y + d * d) / 12);
        }).ToArray()).ToArray();
        using var image = new Image(slices, new int3(n, n, depth)); image.WriteMRC(path, pixelAngstrom, true);
    }

    static WarpTomoStageStatus? StageOf(Fixture f, string series, string stage) =>
        f.Session.Series.FirstOrDefault(s => s.Name == series)?.Stages.GetValueOrDefault(stage);
    static bool Matched(WarpTomoSeries s) => s.State == WarpTomoSeriesState.Imported && s.Stages.GetValueOrDefault("match") == WarpTomoStageStatus.Done;
    /// <summary>Every series is matched and counted in the histograms.</summary>
    static bool AllMatched(Fixture f, int count) => f.Session.Series.Count(Matched) == count && f.Session.Picking.Tomograms == count;
    static WarpTomoSession.PickValues Picks(WarpTomoSeries s) => WarpTomoSession.ReadPicks(s.MatchTablePath, MatchDepthAngstrom);

    /// <summary>
    /// The bins of the score and depth histograms, as Select particles bins them: 0.1 σ over a whole number of σ, and one
    /// reconstructed voxel (8 Å here) over the tomogram's depth; amplitude's are 64 over its range.
    /// </summary>
    static int ScoreBins(double maximum) => (int)Math.Round(maximum * 10);
    static int DepthBins(double depthAngstrom) => (int)Math.Round(depthAngstrom / 8);
    static int Bins(WarpTomoPickMetric metric, WarpTomoPickAxis axis) => metric switch
    {
        WarpTomoPickMetric.Score => ScoreBins(axis.Maximum), WarpTomoPickMetric.Depth => DepthBins(axis.Maximum), _ => 64
    };
    /// <summary>The histograms counted from scratch: every current picks table, over the session's axes.</summary>
    static void AssertHistogramsAreARecount(Fixture f)
    {
        var p = f.Session.Picking;
        Assert.Equal(Math.Floor(p.Score.Maximum), p.Score.Maximum);
        int[] Count(Func<WarpTomoSession.PickValues, float[]> values, WarpTomoPickMetric metric)
        {
            var axis = p.Axis(metric); int bins = Bins(metric, axis);
            var counts = new int[bins];
            foreach (var s in f.Session.Series.Where(Matched))
                foreach (float v in values(Picks(s))) if (float.IsFinite(v)) counts[GrowingAxis.Bin(v, axis.Maximum, bins)]++;
            return counts;
        }
        Assert.Equal(Count(v => v.Score, WarpTomoPickMetric.Score), p.Score.Counts);
        Assert.Equal(Count(v => v.Depth, WarpTomoPickMetric.Depth), p.Depth.Counts);
        Assert.Equal(Count(v => v.Amplitude, WarpTomoPickMetric.Amplitude), p.Amplitude.Counts);
        Assert.Equal(f.Session.Series.Where(Matched).Sum(s => (long)Picks(s).Score.Length), p.Picks);
        Assert.All(f.Session.Series.Where(Matched), s => Assert.Equal(Picks(s).Score.Length, s.Picks));
    }
    static int Within(WarpTomoScoreBounds bounds, WarpTomoSeries s)
    {
        var p = Picks(s);
        return Enumerable.Range(0, p.Score.Length).Count(i => bounds.Contains(s.Name, p.Score[i], p.Depth[i], p.Amplitude[i]));
    }
    static void AssertWithinBoundsAreARecount(Fixture f)
    {
        var applied = f.Session.Picking.Applied!;
        Assert.All(f.Session.Series.Where(Matched), s => Assert.Equal(Within(applied, s), s.PicksWithinBounds));
        // The session's particles leave excluded series out.
        Assert.Equal(f.Session.Series.Where(s => Matched(s) && !s.Excluded).Sum(s => (long)Within(applied, s)), f.Session.Picking.PicksWithinBounds);
        // The picks the Picking sub-tab shows are those counted, with their positions and scores from the table.
        Assert.All(f.Session.Series.Where(Matched), s =>
        {
            var p = Picks(s);
            int[] within = [.. Enumerable.Range(0, p.Score.Length).Where(i => applied.Contains(s.Name, p.Score[i], p.Depth[i], p.Amplitude[i]))];
            var shown = f.Session.PicksWithinBounds(s.Name)!;
            Assert.Equal(within.Select(i => p.Score[i]), shown.Score);
            Assert.Equal(within.Select(i => (p.X[i], p.Y[i], p.Z[i])), shown.X.Select((x, i) => (x, shown.Y[i], shown.Z[i])));
        });
    }

    /// <summary>Waits until every matched series is counted under the applied bounds.</summary>
    static Task CountedAsync(Fixture f) => f.UntilAsync(() => f.Session.Picking.PicksWithinBounds != null);

    // Each series is matched once its CTF is current, from a copy of its CTF snapshot. Its picks join the histograms; a
    // peak without a score is not a pick. The bounds, once applied, count the picks within them per tomogram, a tomogram's
    // own minimum score included. A series that drops out leaves the histograms, a matching made anew is counted anew, an
    // axis grows to take higher values and keeps its range when they leave, and all of it is saved with the state.
    [Fact]
    public async Task SeriesAreMatchedAfterTheirCtfAndTheHistogramsCountTheirPicks()
    {
        await using var f = new Fixture(s => Matching(s, FileTemplate()));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        f.WriteSeries("A"); f.WriteSeries("unscoredB"); f.WriteSeries("C");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 3), 120);

        var template = f.Session.Template;
        Assert.True(template.Ready);
        Assert.Equal((Path.Combine(f.Root, "template", "blob.mrc"), 5m, true, false, "blob"),
            (template.Template!.SourcePath, template.Template.PixelSizeAngstrom, template.Template.PixelSizeFromHeader, template.Template.Flipped, template.Template.Name));
        Assert.Equal(template.Template.SourcePath, template.Template.Path);
        foreach (var s in f.Session.Series)
        {
            Assert.True(Finished(s));
            Assert.Equal(s.StageKeys["match"], s.Completed["match"]);
            Assert.Null(s.MatchFailure);
            Assert.Equal(File.ReadAllBytes(Path.Combine(f.Session.SeriesDirectory, "stages", s.Name + ".ctf.xml")), File.ReadAllBytes(Path.Combine(f.Session.MatchFolder(s.Name), s.Name + ".xml")));
            Assert.All([s.MatchTablePath, s.MatchScorePath, s.MatchAnglesPath], path => Assert.True(File.Exists(path), path));
            Assert.StartsWith(Path.Combine(f.Session.MatchFolder(s.Name), "matching") + Path.DirectorySeparatorChar, s.MatchTablePath);
            Assert.True(s.Picks > 0);
            Assert.Null(s.PicksWithinBounds);
            Assert.Null(f.Session.PicksWithinBounds(s.Name));
        }
        Assert.Equal(0, Picks(Named(f, "A")).Rejected);
        Assert.True(Picks(Named(f, "unscoredB")).Rejected > 0);
        // The mock's scores are 0.3 to 0.8 σ and its amplitudes about 1: the axes keep their first ranges, score in 80
        // bins of 0.1 σ and the 640 Å depth in 80 bins of one 8 Å voxel.
        var picking = f.Session.Picking;
        Assert.Equal((8.0, (double)MatchDepthAngstrom, 2.0, 3), (picking.Score.Maximum, picking.Depth.Maximum, picking.Amplitude.Maximum, picking.Tomograms));
        Assert.Equal((80, 80, 64), (picking.Score.Counts.Length, picking.Depth.Counts.Length, picking.Amplitude.Counts.Length));
        Assert.Equal((null, null, null), (picking.Applied, picking.Kept, picking.PicksWithinBounds));
        AssertHistogramsAreARecount(f);
        Assert.Equal(f.Session.Picking.Score.Counts, Enumerable.Range(0, f.Session.Picking.Score.Counts.Length).Select(i => f.Session.Series.Sum(s => f.Session.TomogramPicking(s.Name)!.Value.Score.Counts[i])));

        // The draft changes nothing counted until it is applied.
        f.Session.SetScoreBounds(new() { MinScore = .5, MinDepthAngstrom = 64, MaxDepthAngstrom = 448 });
        f.Session.SetTomogramMinimumScore("A", .65);
        Assert.Throws<ArgumentException>(() => f.Session.SetTomogramMinimumScore("Z", .65));
        Assert.Throws<ArgumentException>(() => f.Session.SetScoreBounds(new() { MinScore = 2, MaxScore = 1 }));
        Assert.Null(f.Session.Picking.Applied);
        Assert.Equal(.65, f.Session.Picking.Draft.TomogramMinimumScores["A"]);
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        Assert.Equal(f.Session.Picking.Draft, f.Session.Picking.Applied);
        await CountedAsync(f);
        AssertWithinBoundsAreARecount(f);
        Assert.All(f.Session.Series, s => Assert.InRange(s.PicksWithinBounds!.Value, 1, s.Picks!.Value - 1));
        // A's own minimum is stricter than the session's.
        var a = Named(f, "A");
        Assert.True(Within(new() { MinScore = .5, MinDepthAngstrom = 64, MaxDepthAngstrom = 448 }, a) > a.PicksWithinBounds);

        // Within ±1° only the untilted image is left: C is no longer imported, and leaves the histograms.
        f.Session.Trim("C", 1);
        await f.UntilAsync(() => Named(f, "C").State == WarpTomoSeriesState.Failed && f.Session.Picking.Tomograms == 2);
        Assert.Equal((null, null), (Named(f, "C").Picks, Named(f, "C").PicksWithinBounds));
        AssertHistogramsAreARecount(f); AssertWithinBoundsAreARecount(f);

        // Loaded again, the histograms, bounds and counts are those saved, and the template is ready before processing
        // starts; nothing is matched anew.
        var saved = f.Session.Picking; var series = f.Session.Series.ToDictionary(s => s.Name);
        ulong fingerprint = f.Session.Template.Template!.Fingerprint;
        await f.StopAsync();
        f.Manager.Remove(f.Identity);
        f.Reload();
        var prepared = f.Session.Template;
        Assert.Equal((fingerprint, true, false, ""), (prepared.Template?.Fingerprint, prepared.Ready, prepared.Preparing, prepared.Problem));
        var loaded = f.Session.Picking;
        Assert.Equal(saved.Score.Counts, loaded.Score.Counts); Assert.Equal(saved.Depth.Counts, loaded.Depth.Counts); Assert.Equal(saved.Amplitude.Counts, loaded.Amplitude.Counts);
        Assert.Equal((saved.Tomograms, saved.Picks, saved.PicksWithinBounds, saved.Applied!.For("A")), (loaded.Tomograms, loaded.Picks, loaded.PicksWithinBounds, loaded.Applied!.For("A")));
        Assert.All(f.Session.Series, s => Assert.Equal((series[s.Name].Picks, series[s.Name].PicksWithinBounds), (s.Picks, s.PicksWithinBounds)));
        // Their picks are read again when the Picking tab asks for them, with processing stopped.
        f.Session.RequestPicks();
        await f.UntilAsync(() => f.Session.Series.Where(Matched).All(s => f.Session.PicksWithinBounds(s.Name) != null)
            && f.Session.Picking.TomogramRows.All(r => r.WithinDraft != null));
        AssertWithinBoundsAreARecount(f);
        var written = f.Session.Series.Where(Matched).ToDictionary(s => s.Name, s => File.GetLastWriteTimeUtc(s.MatchTablePath));
        await f.StartAsync(heavy: true);
        await f.PassesAsync();
        Assert.All(f.Session.Series.Where(Matched), s => Assert.Equal(written[s.Name], File.GetLastWriteTimeUtc(s.MatchTablePath)));

        // C comes back and is counted, in the histograms and under the bounds still applied.
        f.Session.Trim("C", null);
        await f.UntilAsync(() => AllMatched(f, 3), 60);
        await CountedAsync(f);
        AssertHistogramsAreARecount(f);
        AssertWithinBoundsAreARecount(f);

        // D scores 20 times higher: the score axis grows by whole σ until its picks fit, in bins of the same 0.1 σ, so what
        // was counted stays in its bins. Gone again, its picks are taken out of the grown axis, which keeps its range.
        int[] before = f.Session.Picking.Score.Counts;
        f.WriteSeries("strongmatchD");
        await f.UntilAsync(() => AllMatched(f, 4), 120);
        await CountedAsync(f);
        Assert.True(f.Session.Picking.Score.Maximum >= 16, $"{f.Session.Picking.Score.Maximum}");
        Assert.Equal(ScoreBins(f.Session.Picking.Score.Maximum), f.Session.Picking.Score.Counts.Length);
        Assert.True(before.Select((c, i) => c <= f.Session.Picking.Score.Counts[i]).All(x => x));
        Assert.Equal((double)MatchDepthAngstrom, f.Session.Picking.Depth.Maximum);
        AssertHistogramsAreARecount(f); AssertWithinBoundsAreARecount(f);
        double grown = f.Session.Picking.Score.Maximum;
        f.Session.Trim("strongmatchD", 1);
        await f.UntilAsync(() => Named(f, "strongmatchD").State == WarpTomoSeriesState.Failed && f.Session.Picking.Tomograms == 3);
        await CountedAsync(f);
        Assert.Equal(grown, f.Session.Picking.Score.Maximum);
        AssertHistogramsAreARecount(f); AssertWithinBoundsAreARecount(f);

        // A matching setting makes every matching anew: the histograms empty, then fill again, and the applied bounds are
        // kept without being applied.
        var applied = f.Session.Picking.Applied;
        var keys = f.Session.Series.Where(Matched).ToDictionary(s => s.Name, s => s.Completed["match"]);
        await f.StopAsync();
        f.Session.Apply(f.Session.Settings with { TemplateMatching = f.Session.Settings.TemplateMatching with { DiameterAngstrom = 50 } });
        Assert.Equal((null, applied, 0), (f.Session.Picking.Applied, f.Session.Picking.Kept, f.Session.Picking.Tomograms));
        Assert.All(f.Session.Picking.Score.Counts, c => Assert.Equal(0, c));
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 3), 60);
        Assert.All(f.Session.Series.Where(Matched), s => Assert.NotEqual(keys[s.Name], s.Completed["match"]));
        Assert.All(f.Session.Series, s => Assert.Null(s.PicksWithinBounds));
        Assert.Null(f.Session.Picking.PicksWithinBounds);
        AssertHistogramsAreARecount(f);
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        Assert.Null(f.Session.Picking.Kept);
        await CountedAsync(f);
        AssertWithinBoundsAreARecount(f);
    }

    // The CTF waits for MissAlignment and matching for the CTF. Matchings fill no more of the Heavy lane than leaves room
    // for the series waiting on it: a series' MissAlignment is issued beside a full lane of them, and taken first.
    [Fact]
    public async Task MatchingLeavesRoomForMissAlignment()
    {
        await using var f = new Fixture(s => Matching(s, FileTemplate() with { Enabled = false }, miss: true));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        string[] first = ["A", "B", "C", "D"];
        foreach (string name in first) f.WriteSeries(name);
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => f.Session.Series.Count == 4 && f.Session.Series.All(Finished), 180);
        Assert.All(f.Session.Series, s => Assert.Equal(WarpTomoStageStatus.Off, s.Stages["match"]));
        await f.StopAsync();

        // Turned on, matching runs for the four series and redoes nothing. Without a Heavy worker, the four matchings fill
        // the lane's capacity; E's MissAlignment is issued beside them.
        var impact = f.Session.Apply(f.Session.Settings with { TemplateMatching = f.Session.Settings.TemplateMatching with { Enabled = true } });
        Assert.Equal([new WarpTomoStageImpact("match", false, "Heavy", 4)], impact.Starts);
        Assert.Empty(impact.Redo);
        f.WriteSeries("E");
        await f.StartAsync();
        var queue = new TaskQueue(new QueueLayout(f.Identity.LaneQueue("heavy")));
        await f.UntilAsync(() => StageOf(f, "E", "miss") is WarpTomoStageStatus.Queued or WarpTomoStageStatus.Running && first.All(name => StageOf(f, name, "match") is WarpTomoStageStatus.Queued or WarpTomoStageStatus.Running), 120);
        Assert.Equal(5, queue.Summary().Pending);
        Assert.Equal(WarpTomoStageStatus.Waiting, Named(f, "E").Stages["match"]);
        var next = queue.PeekOne()!;
        Assert.Equal("miss", next.Stage);
        Assert.Contains("-E-miss-", next.TaskId);
        Assert.StartsWith(TaskQueue.PriorityPrefix, next.TaskId);

        f.StartHeavyWorker();
        await f.UntilAsync(() => f.Session.Series.All(Finished) && AllMatched(f, 5), 120);
        // E's matching is made from the CTF fitted on MissAlignment's result.
        Assert.Equal(Snapshot(f, "E", "ctf").TiltAxisOffsetX, new TiltSeries(Path.Combine(f.Session.MatchFolder("E"), "E.tomostar")).TiltAxisOffsetX);
    }

    // Each source of the template holds only matching while it cannot be prepared, with the reason, and is matched with
    // once it can. An EMDB map is downloaded whole or not kept: one EMDB cannot send, sends cut short or stops sending is
    // tried again a while later, an entry EMDB does not have only once the settings change. The map is downloaded once
    // and serves a flipped template, its copy mirrored along X, named by its fingerprint. A job's output is read where it
    // is, and the EMDB maps no longer named go. A file is matched with by its contents, a cube with a pixel size, the one
    // set reaching the worker; touched again it redoes nothing, new contents redo every matching.
    [Fact]
    public async Task EachTemplateSourceIsMatchedWithOnceItCanBePrepared()
    {
        var emdbSource = new WarpTomoTemplateMatching { Enabled = true, TemplateSource = WarpTomoTemplateSource.Emdb, EmdbEntry = 77, DiameterAngstrom = 40 };
        await using var f = new Fixture(s => Matching(s, emdbSource));
        var emdb = new FakeEmdb(); f.Session.EmdbClient = emdb; f.Session.EmdbStallTimeout = TimeSpan.FromSeconds(1);
        foreach (var reply in new[] { FakeEmdb.Reply.Unreachable, FakeEmdb.Reply.Truncated, FakeEmdb.Reply.Stalled }) emdb.Replies.Enqueue(reply);
        // A failed preparation is tried again a while later: each step moves the session's clock past that while.
        var offset = TimeSpan.Zero; f.Session.Clock = () => DateTime.UtcNow + offset;
        void Later() => offset += 2 * f.Session.TemplateRetryInterval;
        Task ProblemAsync(string problem, int seconds = 55) => f.UntilAsync(() => f.Session.Template.Problem == problem, seconds);
        string[] EmdbFiles() => Directory.Exists(f.Session.EmdbDirectory) ? Directory.GetFiles(f.Session.EmdbDirectory) : [];

        f.WriteSeries("A");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => f.Session.Template.Problem.Length > 0 && StageOf(f, "A", "ctf") == WarpTomoStageStatus.Done, 120);
        Assert.Equal("The template EMD-0077 cannot be prepared: EMDB is not reachable.", f.Session.Template.Problem);
        Assert.Equal(WarpTomoStageStatus.Held, Named(f, "A").Stages["match"]);
        await f.PassesAsync();
        Assert.Equal(1, emdb.Downloads);
        Later();
        await f.UntilAsync(() => f.Session.Template.Problem.StartsWith("The template EMD-0077 cannot be prepared: The downloaded map is incomplete:", StringComparison.Ordinal));
        Assert.Equal(2, emdb.Downloads); Assert.Empty(EmdbFiles());
        Later();
        await ProblemAsync("The template EMD-0077 cannot be prepared: EMDB sent nothing for 1 s.");
        Assert.Equal(3, emdb.Downloads); Assert.Empty(EmdbFiles());
        Later();
        await f.UntilAsync(() => AllMatched(f, 1), 60);
        var template = f.Session.Template.Template!;
        string map = Path.Combine(f.Session.EmdbDirectory, "emd_0077.mrc");
        Assert.Equal((4, 1), (emdb.Downloads, emdb.Entries));
        Assert.Equal(("EMD-0077", map, map, "emd_0077", "Synthetic entry"), (template.Source, template.SourcePath, template.Path, template.Name, template.Emdb!.Title));
        Assert.Equal([Path.ChangeExtension(map, ".json"), map], EmdbFiles().Order());
        ulong key = Named(f, "A").Completed["match"];

        await f.StopAsync();
        f.Session.Apply(f.Session.Settings with { TemplateMatching = emdbSource with { FlipTemplate = true } });
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => f.Session.Template is { Ready: true, Template.Flipped: true } && AllMatched(f, 1), 60);
        Assert.Equal((4, 1), (emdb.Downloads, emdb.Entries));
        var flipped = f.Session.Template.Template!;
        Assert.Equal((Path.Combine(f.Session.TemplateDirectory, $"{WarpTomoTemplate.FingerprintOf(template.Hash, flipped.PixelSizeAngstrom, true):x16}.mrc"), "emd_0077_flipx", template.Hash),
            (flipped.Path, flipped.Name, flipped.Hash));
        Assert.NotEqual(key, Named(f, "A").Completed["match"]);
        Assert.Contains("emd_0077_flipx", Named(f, "A").MatchTablePath);
        using (var source = Image.FromFile(map)) using (var mirror = Image.FromFile(flipped.Path))
        {
            float[] s = source.GetHost(Intent.Read)[8], m = mirror.GetHost(Intent.Read)[8];
            Assert.All(Enumerable.Range(0, 16 * 16), i => Assert.Equal(s[i / 16 * 16 + 15 - i % 16], m[i], 1e-6f));
            Assert.NotEqual(s, m);
        }

        // Unflipped again, the kept map is matched with as before.
        await f.StopAsync();
        f.Session.Apply(f.Session.Settings with { TemplateMatching = emdbSource });
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => f.Session.Template is { Ready: true, Template.Flipped: false } && AllMatched(f, 1), 60);
        Assert.Equal((4, key), (emdb.Downloads, Named(f, "A").Completed["match"]));

        // An entry EMDB does not have is not asked for again.
        await f.StopAsync();
        emdb.Replies.Enqueue(FakeEmdb.Reply.Missing);
        f.Session.Apply(f.Session.Settings with { TemplateMatching = emdbSource with { EmdbEntry = 78 } });
        await f.StartAsync(heavy: true);
        await ProblemAsync("The template EMD-0078 cannot be prepared: EMDB has no entry EMD-0078.");
        Later();
        await f.PassesAsync();
        Assert.Equal(5, emdb.Downloads);

        // A job's output: looked up on the job running the session, and read where it is.
        await f.StopAsync();
        var jobSource = emdbSource with { TemplateSource = WarpTomoTemplateSource.JobOutput, TemplateJobId = 5, TemplatePort = "Maps", TemplateMapIndex = 1 };
        f.Session.Apply(f.Session.Settings with { TemplateMatching = jobSource });
        WriteTemplate(Path.Combine(f.Root, "J5", "class2.mrc"), 5);
        string? output = null; bool busy = true;
        f.Session.TemplateOutputs = (job, port, index) => busy ? throw new InvalidOperationException("The model is busy.")
            : output != null && (job, port, index) == (5, "Maps", 1) ? (output, null) : (null, "J5 has not finished.");
        await f.StartAsync(heavy: true);
        await ProblemAsync("The template J5 · Maps 2 could not be looked up: The model is busy.");
        busy = false;
        await ProblemAsync("J5 has not finished.");
        Assert.Equal(WarpTomoStageStatus.Held, Named(f, "A").Stages["match"]);
        output = Path.Combine("J5", "class2.mrc");
        await f.UntilAsync(() => AllMatched(f, 1), 60);
        template = f.Session.Template.Template!;
        Assert.Equal(("J5 · Maps 2", Path.Combine(f.Root, "J5", "class2.mrc"), "J5_Maps_2"), (template.Source, template.Path, template.Name));
        // Nothing is copied, and the maps downloaded before go.
        await f.UntilAsync(() => !Directory.EnumerateFiles(f.Session.TemplateDirectory, "*", SearchOption.AllDirectories).Any());

        // A file: missing, not a map, not a cube, without a pixel size, then with one set.
        await f.StopAsync();
        string path = Path.Combine(f.Root, TemplateFile);
        f.Session.Apply(f.Session.Settings with { TemplateMatching = FileTemplate() });
        await f.StartAsync(heavy: true);
        await ProblemAsync($"The template {path} cannot be read.");
        Assert.Equal(WarpTomoStageStatus.Held, Named(f, "A").Stages["match"]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, "not a map");
        await f.UntilAsync(() => f.Session.Template.Problem.StartsWith($"The template {path} cannot be prepared", StringComparison.Ordinal));
        WriteTemplate(path, 5, depth: 8);
        await ProblemAsync($"The template {path} is 16×16×8 voxels; matching needs a cube.");
        WriteTemplate(path, 0);
        await ProblemAsync($"The template {path} gives no pixel size; set it.");
        Assert.Equal(template, f.Session.Template.Template);
        await f.StopAsync();
        f.Session.Apply(f.Session.Settings with { TemplateMatching = FileTemplate() with { TemplatePixelSizeAngstrom = 6 } });
        // Before a Heavy worker takes it, the matching asks for the template at the pixel size set.
        await f.StartAsync();
        var queue = new TaskQueue(new QueueLayout(f.Identity.LaneQueue("heavy")));
        await f.UntilAsync(() => StageOf(f, "A", "match") is WarpTomoStageStatus.Queued or WarpTomoStageStatus.Running, 60);
        var command = queue.PeekOne()!.Main.Single(c => c.Name == WorkerCommandNames.TomoMatch);
        Assert.Equal((6m, path), (((ProcessingOptionsTomoFullMatch)command.Content[1]).TemplatePixel, (string)command.Content[2]));
        f.StartHeavyWorker();
        await f.UntilAsync(() => AllMatched(f, 1), 60);
        Assert.Equal((6m, false), (f.Session.Template.Template!.PixelSizeAngstrom, f.Session.Template.Template.PixelSizeFromHeader));
        key = Named(f, "A").Completed["match"];

        // Touched again: the same contents, nothing made anew.
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        await f.UntilAsync(() => f.Session.Template.Template!.SourceWriteTicks == File.GetLastWriteTimeUtc(path).Ticks && f.Session.Template.Ready);
        await f.PassesAsync();
        Assert.Equal(key, Named(f, "A").Completed["match"]);

        // New contents: matched anew. The template's status is current at once, the series' as the pass ends.
        string hash = f.Session.Template.Template.Hash;
        WriteTemplate(path, 0, shift: -1);
        await f.UntilAsync(() => f.Session.Template.Template!.Hash != hash && AllMatched(f, 1) && Named(f, "A").Completed["match"] != key, 60);
        AssertHistogramsAreARecount(f);
    }

    // Applied bounds stay applied while the matchings they were applied to stay the session's: a series matched anew is
    // counted under them, and a checkpoint estimated again with the same verdict changes nothing. A handedness flipped by
    // the estimate, or a CTF setting, makes every matching anew, and the bounds are kept without being applied.
    [Fact]
    public async Task AppliedBoundsAreKeptOnlyWhenTheSessionsMatchingsChange()
    {
        await using var f = new Fixture(s =>
        {
            var m = Matching(s, FileTemplate());
            return m with { Checkpoint = m.Checkpoint with { DefocusHandedness = WarpTomoHandedness.Estimate, SeriesForTiltAxis = 1, SeriesForHandedness = 1 } };
        });
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        f.WriteSeries("A"); f.WriteSeries("B");
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 2) && f.Session.Checkpoint is { Phase: WarpTomoCheckpointPhase.Settled, Flipped: false }, 120);
        string member = f.Session.Checkpoint.State.Members.Single(), other = member == "A" ? "B" : "A";
        f.Session.SetScoreBounds(new() { MinScore = .5 });
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        var bounds = f.Session.Picking.Applied;
        await CountedAsync(f);

        // One series matched anew is counted under the bounds still applied.
        ulong key = Named(f, other).Completed["match"];
        f.Session.Trim(other, 30);
        await f.UntilAsync(() => Named(f, other).Completed.GetValueOrDefault("match") is { } k && k != key && AllMatched(f, 2), 120);
        await CountedAsync(f);
        Assert.Equal((bounds, null), (f.Session.Picking.Applied, f.Session.Picking.Kept));
        AssertWithinBoundsAreARecount(f);

        // Estimated again from the other series, the handedness is the same: nothing is matched anew.
        var keys = f.Session.Series.ToDictionary(s => s.Name, s => s.Completed["match"]);
        f.Session.ReEstimateCheckpoint();
        await f.UntilAsync(() => f.Session.Checkpoint is { Phase: WarpTomoCheckpointPhase.Settled, Flipped: false } c && c.State.Members.SequenceEqual([other]) && AllMatched(f, 2), 120);
        Assert.Equal((bounds, null), (f.Session.Picking.Applied, f.Session.Picking.Kept));
        Assert.All(f.Session.Series, s => Assert.Equal(keys[s.Name], s.Completed["match"]));
        await CountedAsync(f);

        // The member lost, its successor's handedness is flipped: every series is matched anew.
        f.WriteSeries("flippedC");
        await f.UntilAsync(() => AllMatched(f, 3), 120);
        f.Session.Trim(other, 1);
        await f.UntilAsync(() => f.Session.Checkpoint is { Phase: WarpTomoCheckpointPhase.Settled, Flipped: true, HandednessStale: false } && AllMatched(f, 2), 120);
        Assert.Equal(["flippedC"], f.Session.Checkpoint.State.Members);
        Assert.Equal((null, bounds), (f.Session.Picking.Applied, f.Session.Picking.Kept));
        Assert.Null(f.Session.Picking.PicksWithinBounds);

        // Applied again, a CTF setting keeps them.
        f.Session.ApplyScoreBounds(f.Session.Picking.DraftVersion);
        await CountedAsync(f);
        await f.StopAsync();
        f.Session.Apply(f.Session.Settings with { SeriesCtf = f.Session.Settings.SeriesCtf with { HighResolutionAngstrom = 8 } });
        Assert.Equal((null, bounds), (f.Session.Picking.Applied, f.Session.Picking.Kept));
    }

    // A failed matching holds only the matching of its series; retried with the same inputs, it is made again.
    [Fact]
    public async Task AFailedMatchingHoldsOnlyItsSeries()
    {
        await using var f = new Fixture(s => Matching(s, FileTemplate()));
        WriteTemplate(Path.Combine(f.Root, TemplateFile), 5);
        f.WriteSeries("good"); f.WriteSeries("broken");
        await f.StartAsync(failCommand: WorkerCommandNames.TomoMatch, failPath: "broken", heavy: true);
        await f.UntilAsync(() => f.Session.Series.Count == 2 && Matched(Named(f, "good")) && Named(f, "broken").Stages.GetValueOrDefault("match") == WarpTomoStageStatus.Failed, 120);
        var broken = Named(f, "broken");
        Assert.Equal("match", broken.MatchFailure!.Stage);
        Assert.Contains("mock", broken.MatchFailure.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Null(broken.StageFailure);
        Assert.All(["stack", "align", "ctf", "reconstruct", "thumbnail"], stage => Assert.Equal(WarpTomoStageStatus.Done, broken.Stages[stage]));
        Assert.Equal(("", null), (broken.MatchTablePath, broken.Picks));
        Assert.Equal(1, f.Session.Picking.Tomograms);
        AssertHistogramsAreARecount(f);
        Assert.Throws<InvalidOperationException>(() => f.Session.RetryMatching("good"));

        await f.StopAsync();
        f.Session.RetryMatching("broken");
        Assert.Null(Named(f, "broken").MatchFailure);
        await f.StartAsync(heavy: true);
        await f.UntilAsync(() => AllMatched(f, 2), 60);
        Assert.Equal(broken.MatchFailure.Key, Named(f, "broken").Completed["match"]);
        AssertHistogramsAreARecount(f);
    }

    /// <summary>EMDB as tests see it: entries with a synthetic map, each download answered by the next reply queued, and a count of what was fetched.</summary>
    sealed class FakeEmdb : IEmdbClient
    {
        public enum Reply { Map, Unreachable, Truncated, Stalled, Missing }
        public readonly ConcurrentQueue<Reply> Replies = new();
        public int Downloads, Entries;
        static readonly Lazy<byte[]> MapBytes = new(() =>
        {
            string path = Path.Combine(Path.GetTempPath(), $"synthetic-emdb-{Guid.NewGuid():N}.mrc");
            try { WriteTemplate(path, 5); return File.ReadAllBytes(path); }
            finally { File.Delete(path); }
        });

        public Task<EmdbEntry> EntryAsync(int id, CancellationToken token)
        {
            Interlocked.Increment(ref Entries);
            return Task.FromResult(new EmdbEntry(id, "Synthetic entry", 3.5m, 5, "C1"));
        }
        public Task<Stream> OpenMapAsync(int id, CancellationToken token)
        {
            Interlocked.Increment(ref Downloads);
            switch (Replies.TryDequeue(out var reply) ? reply : Reply.Map)
            {
                case Reply.Unreachable: throw new HttpRequestException("EMDB is not reachable.");
                case Reply.Missing: throw new EmdbEntryMissingException(id);
                case Reply.Stalled: return Task.FromResult<Stream>(new StalledStream());
                case Reply.Truncated: return Task.FromResult(Compressed(MapBytes.Value[..(MapBytes.Value.Length / 2)]));
                default: return Task.FromResult(Compressed(MapBytes.Value));
            }
        }
        static Stream Compressed(byte[] bytes)
        {
            var compressed = new MemoryStream();
            using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(bytes);
            compressed.Position = 0;
            return compressed;
        }
        /// <summary>A response that never sends a byte.</summary>
        sealed class StalledStream : Stream
        {
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) { await Task.Delay(Timeout.Infinite, token); return 0; }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => ReadAsync(buffer.AsMemory(offset, count), token).AsTask();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    sealed partial class Fixture
    {
        /// <summary>Starts a Heavy lane worker beside those already running.</summary>
        public void StartHeavyWorker() => StartWorker("heavy", null, null);
    }
}
