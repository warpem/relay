namespace Refund.DataModel;

/// <summary>
/// How far one clear or delete of a job's files has got, reported while it runs: the phase it is in and, where the phase
/// has a measure, how many of its counted items are done. Lives in memory only, on <see cref="Job.RemovalProgress"/>.
/// </summary>
public sealed class RemovalProgress
{
    public const string SavingSessionState = "Saving session state";
    public const string CountingFiles = "Counting files";
    public const string DeletingFiles = "Deleting files";

    private readonly object _gate = new();
    private string _phase;
    private long? _total;
    private long _done;

    /// <summary>Starts <paramref name="phase"/> with nothing done, counting towards <paramref name="total"/> if it has one.</summary>
    public void Begin(string phase, long? total = null)
    {
        lock (_gate) { _phase = phase; _total = total; _done = 0; }
    }

    /// <summary>One more item of the current phase is done.</summary>
    public void Advance()
    {
        lock (_gate) _done++;
    }

    public RemovalStep Current
    {
        get { lock (_gate) return new(_phase, _done, _total); }
    }
}

/// <summary>A <see cref="RemovalProgress"/> as of one moment.</summary>
/// <param name="Phase">Null before the first phase starts.</param>
/// <param name="Total">Null when the phase has no measure (or could not count it): it shows as indeterminate.</param>
public sealed record RemovalStep(string Phase, long Done, long? Total)
{
    /// <summary>Done out of total, at most 1; null without a total.</summary>
    public double? Fraction => Total is not { } total ? null : total == 0 ? 1 : Math.Min(1, (double)Done / total);
}
