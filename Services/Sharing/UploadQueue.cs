using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SLSKDONET.Services.Sharing;

/// <summary>The limits the upload queue works to, read again at every decision.</summary>
public readonly record struct UploadLimits(int Slots, int FilesPerPerson);

public enum UploadRequestOutcome
{
    /// <summary>Queued; the caller runs the upload once its turn comes.</summary>
    Accepted,

    /// <summary>The same person already asked for this file; nothing new to run.</summary>
    AlreadyQueued,

    /// <summary>Over the person's limit, or the queue is full: answer <see cref="UploadQueue.TooManyFilesReply"/>.</summary>
    TooManyFiles
}

public enum UploadEntryState
{
    Uploading,
    Waiting,

    /// <summary>Held by the download gate until the person replies with their word.</summary>
    WaitingForWord
}

/// <summary>One file in the queue as the Users page shows it.</summary>
public sealed record UploadQueueEntry(string Username, string Filename, UploadEntryState State, DateTime RequestedAtUtc);

/// <summary>One file one person asked for. Its token stops the wait or the transfer.</summary>
public sealed class UploadTicket
{
    private readonly TaskCompletionSource _turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();

    internal UploadTicket(string username, string filename, long order)
    {
        Username = username;
        Filename = filename;
        Order = order;
        RequestedAtUtc = DateTime.UtcNow;
    }

    public DateTime RequestedAtUtc { get; }

    public string Username { get; }
    public string Filename { get; }
    internal long Order { get; }

    /// <summary>Cancelled when the upload must stop: sharing turned off, the person blocked.</summary>
    public CancellationToken Token => _stop.Token;

    /// <summary>Completes when this file may start; cancelled if it is stopped while waiting.</summary>
    public Task WaitForTurnAsync() => _turn.Task;

    internal void GiveTurn() => _turn.TrySetResult();

    internal void Stop()
    {
        // The token first: whoever waits looks at it to tell a stop from a failure.
        _stop.Cancel();
        _turn.TrySetCanceled(_stop.Token);
    }
}

/// <summary>
/// Decides who ORBIT uploads to next. Soulseek.NET started every accepted request at once and only held
/// them back with one upload per person and 10 in total, so one person could queue a whole library and
/// ORBIT told everyone its queue was empty. Here: a set number of slots, one upload per person at a time,
/// people take turns, a limit on how many files one person can have waiting, and true answers about the
/// queue. Thread-safe.
/// </summary>
public sealed class UploadQueue
{
    /// <summary>The most upload slots a user can set; also the ceiling given to Soulseek.NET.</summary>
    public const int MostSlots = 20;

    /// <summary>The most files a user can let one person have waiting.</summary>
    public const int MostFilesPerPerson = 1000;

    /// <summary>A safety cap on everything waiting, whatever the per-person limit.</summary>
    public const int MostWaitingInTotal = 5000;

    /// <summary>The reply other Soulseek clients understand for "you have asked for too much".</summary>
    public const string TooManyFilesReply = "Too many files";

    private readonly object _lock = new();
    private readonly Func<UploadLimits> _limits;
    private readonly Func<string, bool> _isHeld;
    private readonly Dictionary<string, Person> _people = new(StringComparer.OrdinalIgnoreCase);
    private long _nextOrder;
    private long _nextTurn;
    private int _running;
    private int _waiting;

    /// <param name="limits">The limits, read again at every decision.</param>
    /// <param name="isHeld">
    /// Whether a person's files must wait whatever the free slots (the download gate: they haven't
    /// replied with their word yet). Asked under the queue's lock, so it must not call back into the queue.
    /// </param>
    public UploadQueue(Func<UploadLimits> limits, Func<string, bool>? isHeld = null)
    {
        _limits = limits ?? throw new ArgumentNullException(nameof(limits));
        _isHeld = isHeld ?? (_ => false);
    }

    public int RunningCount
    {
        get { lock (_lock) return _running; }
    }

    public int WaitingCount
    {
        get { lock (_lock) return _waiting; }
    }

    /// <summary>The slot count in force, after clamping what the user set.</summary>
    public int Slots => Normalise(_limits()).Slots;

    /// <summary>True when a new request from someone not yet uploading would start at once.</summary>
    public bool HasFreeSlot
    {
        get
        {
            lock (_lock)
            {
                var startable = _people.Values.Count(CanStart);
                return Slots - _running - startable > 0;
            }
        }
    }

    public (UploadRequestOutcome Outcome, UploadTicket? Ticket) Request(string username, string filename)
    {
        ArgumentException.ThrowIfNullOrEmpty(username);
        ArgumentException.ThrowIfNullOrEmpty(filename);

        var limits = Normalise(_limits());
        lock (_lock)
        {
            if (!_people.TryGetValue(username, out var person))
            {
                person = new Person(username);
                _people[username] = person;
            }

            if (person.Holds(filename))
                return (UploadRequestOutcome.AlreadyQueued, null);

            if (person.Count >= limits.FilesPerPerson || _waiting >= MostWaitingInTotal)
            {
                if (person.Count == 0)
                    _people.Remove(username);
                return (UploadRequestOutcome.TooManyFiles, null);
            }

            var ticket = new UploadTicket(username, filename, ++_nextOrder);
            person.Waiting.Add(ticket);
            _waiting++;
            StartWhatFits(limits);
            return (UploadRequestOutcome.Accepted, ticket);
        }
    }

    /// <summary>The file is done, failed or was stopped: free its place and start the next one.</summary>
    public void Finish(UploadTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        var limits = Normalise(_limits());
        lock (_lock)
        {
            if (!_people.TryGetValue(ticket.Username, out var person))
                return;

            if (ReferenceEquals(person.Running, ticket))
            {
                person.Running = null;
                _running--;
            }
            else if (person.Waiting.Remove(ticket))
            {
                _waiting--;
            }

            if (person.Count == 0)
                _people.Remove(ticket.Username);

            StartWhatFits(limits);
        }
    }

    /// <summary>The limits changed (more slots) or someone was let through: start whatever now fits.</summary>
    public void LimitsChanged()
    {
        var limits = Normalise(_limits());
        lock (_lock)
            StartWhatFits(limits);
    }

    /// <summary>
    /// Where this file stands: 0 while it uploads, else its place in the order the waiting files start.
    /// People take turns in a fixed rotation, so the n-th waiting file of a person starts after n full
    /// rounds (each other person's first n files) and after those ahead of them in the rotation in the
    /// last round. An estimate: it assumes slots free up one at a time.
    /// </summary>
    public int? PlaceInQueue(string username, string filename)
    {
        lock (_lock)
        {
            if (!_people.TryGetValue(username, out var person))
                return null;
            if (person.Running != null && SameFile(person.Running.Filename, filename))
                return 0;

            var index = person.Waiting.FindIndex(t => SameFile(t.Filename, filename));
            if (index < 0)
                return null;

            var place = 1;
            foreach (var other in _people.Values)
            {
                if (ReferenceEquals(other, person))
                {
                    place += index;
                    continue;
                }

                if (_isHeld(other.Name))
                    continue; // held files don't start until that person is let through

                place += Math.Min(other.Waiting.Count, index);
                if (other.Waiting.Count > index && GoesBefore(other, person))
                    place++;
            }

            return place;
        }
    }

    // The rotation order StartWhatFits uses: fewest recent turns first, then who asked first.
    private static bool GoesBefore(Person a, Person b)
        => a.LastTurn < b.LastTurn
           || (a.LastTurn == b.LastTurn && a.Waiting.Count > 0 && b.Waiting.Count > 0 && a.Waiting[0].Order < b.Waiting[0].Order);

    /// <summary>Stops everything, waiting and running (sharing was turned off).</summary>
    public void StopAll() => StopWhere(_ => true);

    /// <summary>Every file uploading or waiting, uploads first, then in the order they asked.</summary>
    public IReadOnlyList<UploadQueueEntry> Snapshot()
    {
        lock (_lock)
        {
            var entries = new List<UploadQueueEntry>();
            foreach (var (name, person) in _people)
            {
                if (person.Running != null)
                    entries.Add(new UploadQueueEntry(name, person.Running.Filename, UploadEntryState.Uploading, person.Running.RequestedAtUtc));

                var state = _isHeld(name) ? UploadEntryState.WaitingForWord : UploadEntryState.Waiting;
                entries.AddRange(person.Waiting.Select(t => new UploadQueueEntry(name, t.Filename, state, t.RequestedAtUtc)));
            }

            return entries
                .OrderBy(e => e.State == UploadEntryState.Uploading ? 0 : 1)
                .ThenBy(e => e.RequestedAtUtc)
                .ToList();
        }
    }

    /// <summary>The people with files waiting or uploading.</summary>
    public IReadOnlyList<string> People()
    {
        lock (_lock)
            return _people.Keys.ToList();
    }

    /// <summary>Stops everything for one person (they were blocked).</summary>
    public void StopPerson(string username)
        => StopWhere(name => string.Equals(name, username, StringComparison.OrdinalIgnoreCase));

    private void StopWhere(Func<string, bool> match)
    {
        var toStop = new List<UploadTicket>();
        lock (_lock)
        {
            foreach (var person in _people.Values.Where(p => match(p.Name)).ToList())
            {
                if (person.Running != null)
                    toStop.Add(person.Running); // keeps its slot until it has really ended (Finish)

                // Out of the queue now, or a running upload that ends during the loop below would
                // hand its slot to a file that is about to be stopped.
                toStop.AddRange(person.Waiting);
                _waiting -= person.Waiting.Count;
                person.Waiting.Clear();

                if (person.Count == 0)
                    _people.Remove(person.Name);
            }
        }

        // Outside the lock: a cancel runs callbacks, and the uploads call Finish when they end.
        foreach (var ticket in toStop)
            ticket.Stop();
    }

    // Under _lock. Fills free slots, one upload per person, giving the turn to whoever waited longest
    // since their last turn; a newcomer goes before people who have had one.
    private void StartWhatFits(UploadLimits limits)
    {
        while (_running < limits.Slots)
        {
            Person? next = null;
            foreach (var person in _people.Values)
            {
                if (!CanStart(person))
                    continue;
                if (next == null || GoesBefore(person, next))
                {
                    next = person;
                }
            }

            if (next == null)
                return;

            var ticket = next.Waiting[0];
            next.Waiting.RemoveAt(0);
            next.Running = ticket;
            next.LastTurn = ++_nextTurn;
            _waiting--;
            _running++;
            ticket.GiveTurn();
        }
    }

    // Under _lock.
    private bool CanStart(Person person)
        => person.Running == null && person.Waiting.Count > 0 && !_isHeld(person.Name);

    internal static UploadLimits Normalise(UploadLimits limits) => new(
        Math.Clamp(limits.Slots, 1, MostSlots),
        Math.Clamp(limits.FilesPerPerson, 1, MostFilesPerPerson));

    private static bool SameFile(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private sealed class Person
    {
        public Person(string name) => Name = name;

        public string Name { get; }
        public List<UploadTicket> Waiting { get; } = new();
        public UploadTicket? Running { get; set; }
        public long LastTurn { get; set; }

        public int Count => Waiting.Count + (Running != null ? 1 : 0);

        public bool Holds(string filename)
            => (Running != null && SameFile(Running.Filename, filename))
               || Waiting.Any(t => SameFile(t.Filename, filename));
    }
}
