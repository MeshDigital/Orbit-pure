using System.Threading;
using System.Threading.Tasks;

namespace SLSKDONET.Services.Downloads;

/// <summary>
/// The active places: how many tracks search or download at once (the user's limit). A track waiting in
/// a peer's queue gives its place back after a short while (plan S9), so one slow peer no longer holds
/// a place for an hour while doing nothing. When that peer starts sending, the track takes a place
/// again, or an extra one when all are busy: the peer is never turned away, since that would lose our
/// place in its queue. Extra places are paid back first: until they are, a place given back doesn't
/// let a new track start.
/// </summary>
public sealed class ActivePlacePool
{
    private readonly SemaphoreSlim _free;
    private readonly object _gate = new();
    private int _extra;

    public ActivePlacePool(SemaphoreSlim free) => _free = free;

    /// <summary>Downloads running beyond the user's limit, because their peers started while all places were busy.</summary>
    public int Extra { get { lock (_gate) return _extra; } }

    /// <summary>A place the caller has already taken from the semaphore.</summary>
    public ActivePlace AlreadyTaken() => new(this);

    internal void TakeEvenIfFull()
    {
        lock (_gate)
        {
            if (!_free.Wait(0)) _extra++;
        }
    }

    internal Task TakeWhenFreeAsync(CancellationToken ct) => _free.WaitAsync(ct);

    internal void Give()
    {
        lock (_gate)
        {
            if (_extra > 0) _extra--;
            else _free.Release();
        }
    }
}

/// <summary>One track's active place. Given back and taken again any number of times; never given twice.</summary>
public sealed class ActivePlace
{
    private readonly ActivePlacePool _pool;
    private int _held = 1;

    internal ActivePlace(ActivePlacePool pool) => _pool = pool;

    public bool IsHeld => Volatile.Read(ref _held) == 1;

    /// <summary>Gives the place back. False when it wasn't held.</summary>
    public bool GiveBack()
    {
        if (Interlocked.Exchange(ref _held, 0) != 1) return false;
        _pool.Give();
        return true;
    }

    /// <summary>The peer started sending: take a place now, an extra one if all are busy.</summary>
    public bool TakeBackEvenIfFull()
    {
        if (Interlocked.CompareExchange(ref _held, 1, 0) != 0) return false;
        _pool.TakeEvenIfFull();
        return true;
    }

    /// <summary>The wait ended without a download: wait for a free place before searching or trying another peer.</summary>
    public async Task TakeBackWhenFreeAsync(CancellationToken ct)
    {
        if (IsHeld) return;
        await _pool.TakeWhenFreeAsync(ct);
        if (Interlocked.CompareExchange(ref _held, 1, 0) != 0)
            _pool.Give(); // taken meanwhile by the peer starting: don't hold two
    }
}
