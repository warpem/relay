namespace Refund.Services.LiveSession;

/// <summary>
/// How often something happens while a session processes: events per hour over the last 10 minutes of the current run, or
/// since it started if that is more recent; null while stopped and during a run's first minute. Not thread-safe: the
/// session calls it under its lock.
/// </summary>
internal sealed class EventRate
{
    internal static readonly TimeSpan Window=TimeSpan.FromMinutes(10);
    private readonly Queue<DateTime> _events=new();
    /// <summary>The events still within the window as of the last <see cref="PerHour"/>.</summary>
    public int Count=>_events.Count;
    /// <summary>Records an event at <paramref name="at"/>; events come in time order.</summary>
    public void Add(DateTime at)=>_events.Enqueue(at);
    public void Clear()=>_events.Clear();
    /// <param name="startedAt">When the current run started; null while stopped.</param>
    public double? PerHour(DateTime now,DateTime? startedAt)
    {
        while(_events.Count>0&&now-_events.Peek()>Window)_events.Dequeue();
        if(startedAt is not {} start)return null;
        var span=now-(start>now-Window?start:now-Window);
        return span<TimeSpan.FromMinutes(1)?null:_events.Count/span.TotalHours;
    }
}
