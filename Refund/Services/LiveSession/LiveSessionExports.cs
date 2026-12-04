namespace Refund.Services.LiveSession;

/// <summary>
/// The exports a live session's export jobs are writing. Each holds a lease while it writes, so the session shows the
/// work and is not unloaded under it; several may run at once.
/// </summary>
/// <param name="sync">The session's lock, which the count is kept under.</param>
/// <param name="disposed">Whether the session is disposed; read under <paramref name="sync"/>.</param>
/// <param name="changed">Publishes the session, outside its lock, once a lease begins or ends.</param>
internal sealed class LiveSessionExports(object sync, Func<bool> disposed, Action changed, string session)
{
    private readonly object _sync = sync;
    private readonly Action _changed = changed;
    private int _active;

    public bool Active { get { lock (_sync) return _active > 0; } }

    public Lease Begin()
    {
        lock (_sync)
        {
            if (disposed()) throw new ObjectDisposedException(session);
            _active++;
        }
        _changed();
        return new(this);
    }

    /// <summary>Under the session's lock: throws unless <paramref name="lease"/> is one of these exports' and still held.</summary>
    public void Check(Lease lease)
    {
        if (!lease.BelongsTo(this)) throw new InvalidOperationException("The export operation lease is no longer active.");
    }

    internal sealed class Lease(LiveSessionExports owner) : IDisposable
    {
        private LiveSessionExports _owner = owner;
        internal bool BelongsTo(LiveSessionExports exports) => ReferenceEquals(Volatile.Read(ref _owner), exports);
        public void Dispose()
        {
            var exports = Interlocked.Exchange(ref _owner, null);
            if (exports == null) return;
            lock (exports._sync) exports._active--;
            exports._changed();
        }
    }
}
