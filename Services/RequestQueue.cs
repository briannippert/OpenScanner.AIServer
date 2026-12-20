using System.Diagnostics;

namespace OpenScanner.AIServer.Services;

/// <summary>
/// What is running and waiting right now, for the web UI's Queue page, and how the last requests
/// went. It only observes: the LLM gate (<see cref="AddressExtractor"/>) and the speech model
/// instances (<see cref="WhisperServerPool"/>) decide the order. Holds no transcript text.
/// </summary>
public sealed class RequestQueue
{
    public const string Transcription = "transcription";
    public const string Llm = "llm";
    private const int RecentKept = 100;

    private readonly object sync = new();
    private readonly List<Item> active = [];
    private readonly LinkedList<Finished> recent = [];
    private long nextId;

    /// <summary>A request from the moment it starts waiting. Dispose it when it ends, however it ends.</summary>
    public sealed class Item(RequestQueue owner, long id, string lane, string job, string? model) : IDisposable
    {
        internal readonly long Id = id, Queued = Stopwatch.GetTimestamp();
        internal readonly string Lane = lane, Job = job;
        internal readonly string? Model = model;
        internal long? Started;
        internal string? Slot;
        internal string? Outcome;

        /// <summary>The request has its turn.</summary>
        public void Start() { lock (owner.sync) Started ??= Stopwatch.GetTimestamp(); }

        /// <summary>
        /// The request was handed to a server that works on one request at a time: it runs once the
        /// requests handed to the same <paramref name="slot"/> before it are done.
        /// </summary>
        public void Assign(string slot)
        {
            lock (owner.sync)
            {
                Slot = slot;
                if (!owner.active.Any(i => i != this && i.Slot == slot && i.Started is not null)) Started ??= Stopwatch.GetTimestamp();
            }
        }

        public void Succeeded() => Outcome = "ok";

        /// <summary>Records why the request failed. Cancelled before its turn means it gave up waiting.</summary>
        public void Failed(Exception ex) => Outcome = ex is not OperationCanceledException ? "error" : Started is null ? "gave_up" : "timeout";

        public void Dispose() => owner.Finish(this);
    }

    public sealed record Active(long Id, string Job, string? Model, bool Running, long WaitMs, long RunMs);
    public sealed record Finished(long Id, string Lane, string Job, string? Model, string Outcome, long WaitMs, long RunMs, DateTimeOffset At);

    public Item Enter(string lane, string job, string? model = null)
    {
        lock (sync)
        {
            var item = new Item(this, ++nextId, lane, job, model);
            active.Add(item);
            return item;
        }
    }

    private void Finish(Item item)
    {
        lock (sync)
        {
            if (!active.Remove(item)) return;
            var now = Stopwatch.GetTimestamp();
            recent.AddFirst(new Finished(item.Id, item.Lane, item.Job, item.Model, item.Outcome ?? "error",
                Ms(item.Queued, item.Started ?? now), item.Started is { } s ? Ms(s, now) : 0, DateTimeOffset.UtcNow));
            while (recent.Count > RecentKept) recent.RemoveLast();
            if (item.Slot is not null && item.Started is not null && active.Find(i => i.Slot == item.Slot && i.Started is null) is { } next)
                next.Started = now;
        }
    }

    /// <summary>The lane's requests, running ones first, then in the order they arrived.</summary>
    public IReadOnlyList<Active> Current(string lane)
    {
        lock (sync)
        {
            var now = Stopwatch.GetTimestamp();
            return active.Where(i => i.Lane == lane).OrderBy(i => i.Started is null).ThenBy(i => i.Id)
                .Select(i => new Active(i.Id, i.Job, i.Model, i.Started is not null, Ms(i.Queued, i.Started ?? now),
                    i.Started is { } s ? Ms(s, now) : 0)).ToList();
        }
    }

    /// <summary>The last requests of both lanes, newest first.</summary>
    public IReadOnlyList<Finished> Recent() { lock (sync) return recent.ToList(); }

    private static long Ms(long from, long to) => (long)Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;
}
