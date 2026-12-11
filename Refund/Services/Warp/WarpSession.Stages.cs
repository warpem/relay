using System.Collections.Immutable;
using Refund.Services.LiveSession;

namespace Refund.Services.Warp;

/// <summary>
/// One stage across the session's movies: how many stand where (<see cref="StageStatus"/>), and the median of its
/// measurement over the current results alone (motion in Å/frame, CTF fit in Å, junk in %, picks and particles per
/// movie); null without current results or a measurement.
/// </summary>
public sealed record WarpStageSummary(string Stage, ImmutableDictionary<StageStatus, int> Counts, double? Median)
{
    public int this[StageStatus status] => Counts.GetValueOrDefault(status);
    public int Done => this[StageStatus.Done] + this[StageStatus.DoneWithWarning];
}

public sealed partial class WarpSession
{
    /// <summary>The stages a movie's dots show, in pipeline order; motion includes averaging.</summary>
    public static readonly string[] DotStages = ["motion", "junk", "ctf", "denoise", "pick", "extract"];
    /// <summary>The ids of the tasks workers have claimed, as the last tick read them from the queue.</summary>
    private HashSet<string> _claimed = [];
    private volatile IReadOnlyList<WarpStageSummary> _stageSummaries = [.. DotStages.Select(s => new WarpStageSummary(s, ImmutableDictionary<StageStatus, int>.Empty, null))];
    /// <summary>Each of <see cref="DotStages"/> across the movies, as the session last refreshed them.</summary>
    public IReadOnlyList<WarpStageSummary> StageSummaries => _stageSummaries;
    /// <summary>Movie tasks issued and not finished: those waiting for a worker and those a worker runs.</summary>
    public (int Waiting, int Running) MovieTasks { get; private set; }
    /// <summary>Movies whose results a change outdated and that wait to be made anew; they are issued before new movies.</summary>
    public int Redoing { get; private set; }

    /// <summary>Under the lock: the movie tasks in flight by movie, with their stages and whether a worker claimed them.</summary>
    private Dictionary<int, (string[] Stages, bool Claimed)> MovieTasksInFlight() => _dispatcher.InFlight.Where(t => t.Value.MovieIndex >= 0)
        .GroupBy(t => t.Value.MovieIndex)
        .ToDictionary(g => g.Key, g => (g.SelectMany(t => (t.Value.Completions ?? []).Select(c => c.Stage)).ToArray(), g.Any(t => _claimed.Contains(t.Key))));

    /// <summary>Under the lock: whether <paramref name="s"/> leaves a dot's stage out.</summary>
    private static bool DotOff(WarpSettings s, string stage) => stage == "denoise" ? !s.Denoise : StageOff(s, stage);
    /// <summary>
    /// Under the lock: the movie's stages in <see cref="DotStages"/> order. A stage of its task in flight runs, or waits for
    /// a worker; a current result is done; a failed movie failed at its first stage without one, and what follows is blocked;
    /// a result made under other inputs is outdated; anything else waits.
    /// </summary>
    private StageStatus[] StagesOf(WarpMovie m, IReadOnlyDictionary<int, (string[] Stages, bool Claimed)> inFlight)
    {
        var result = new StageStatus[DotStages.Length];
        var task = inFlight.GetValueOrDefault(m.Index);
        bool failed = false;
        for (int i = 0; i < DotStages.Length; i++)
        {
            string stage = DotStages[i];
            string[] parts = PartsOf(stage);
            if (DotOff(Settings, stage)) result[i] = StageStatus.Off;
            else if (task.Stages != null && parts.Any(task.Stages.Contains)) result[i] = task.Claimed ? StageStatus.Running : StageStatus.Queued;
            else if (parts.All(p => Current(m, p))) result[i] = StageStatus.Done;
            else if (m.Failed) { result[i] = failed ? StageStatus.Blocked : StageStatus.Failed; failed = true; }
            else if (parts.Any(m.Completed.ContainsKey)) result[i] = StageStatus.Outdated;
            else result[i] = StageStatus.Waiting;
        }
        return result;
    }
    /// <summary>Whether the movie is being made anew: a stage is outdated, or its task makes a stage that had a result.</summary>
    private static bool Redone(WarpMovie m, StageStatus[] stages)
    {
        for (int i = 0; i < stages.Length; i++)
            if (stages[i] == StageStatus.Outdated || stages[i] is StageStatus.Queued or StageStatus.Running && PartsOf(DotStages[i]).Any(m.Completed.ContainsKey)) return true;
        return false;
    }
    /// <summary>The stages a dot stands for: motion's dot covers the average made with it.</summary>
    private static string[] PartsOf(string stage) => stage == "motion" ? ["motion", "average"] : [stage];
    /// <summary>A stage's measurement of a movie, the one its median is taken of; null for a stage without one.</summary>
    private static double? Measure(WarpMovie m, string stage) => stage switch
    {
        "motion" => m.Motion,
        "ctf" => m.Ctf,
        "junk" => m.Junk,
        "pick" => m.Picks,
        "extract" => m.Particles,
        _ => null
    };
    /// <summary>
    /// Under the lock, from <see cref="RefreshStates"/>: every movie's stages, the stages' summaries, the tasks in flight, and
    /// the movies waiting to be made anew.
    /// </summary>
    private void RefreshStages()
    {
        var inFlight = MovieTasksInFlight();
        var counts = DotStages.Select(_ => new Dictionary<StageStatus, int>()).ToArray();
        var values = DotStages.Select(_ => new List<double>()).ToArray();
        int redoing = 0;
        foreach (var m in _movies)
        {
            var stages = StagesOf(m, inFlight);
            if (m.Stages == null || !m.Stages.AsSpan().SequenceEqual(stages)) { m.Stages = stages; _changedRows.Add(m.Index); }
            for (int i = 0; i < stages.Length; i++)
            {
                counts[i][stages[i]] = counts[i].GetValueOrDefault(stages[i]) + 1;
                if (stages[i] == StageStatus.Done && Measure(m, DotStages[i]) is { } v && double.IsFinite(v)) values[i].Add(v);
            }
            if (!m.Failed && Redone(m, stages)) redoing++;
        }
        _stageSummaries = [.. DotStages.Select((s, i) => new WarpStageSummary(s, counts[i].ToImmutableDictionary(), Median(values[i])))];
        int claimed = inFlight.Count(t => t.Value.Claimed);
        MovieTasks = (inFlight.Count - claimed, claimed);
        Redoing = redoing;
    }
    private static double? Median(List<double> values)
    {
        if (values.Count == 0) return null;
        values.Sort();
        int n = values.Count;
        return n % 2 == 1 ? values[n / 2] : (values[n / 2 - 1] + values[n / 2]) / 2;
    }
}
