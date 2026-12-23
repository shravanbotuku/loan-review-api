namespace LoanReview.Api;

// Done: decided and audited. NotRecorded: audit did not record it, so nothing was saved.
// Busy: another decision for the same application did not finish in time.
public enum DecideResult { Done, NotFound, AlreadyDecided, NotRecorded, Busy }

// Where applications and decisions are kept. Two implementations: in memory (below) and PostgreSQL
// (PostgresApplicationStore). Program.cs picks one: PostgreSQL when DATABASE_HOST is set.
// Every method is async because the PostgreSQL one waits for the network.
public interface IApplicationStore
{
    Task<bool> TryAddAsync(Application app, CancellationToken ct);
    Task<Application?> GetAsync(Guid id, CancellationToken ct);

    // The queue: oldest first, so staff work through it in order.
    Task<List<Application>> ListAsync(string status, CancellationToken ct);

    // Records a decision, but only if the application is still "submitted". Two reviewers cannot both decide.
    // The decision must be audited or it does not stand: the store calls record (which writes the audit event) while the
    // decision is still undoable, keeps the decision only if record answers true, and otherwise (false, an error, a crash)
    // leaves the application as it was.
    Task<DecideResult> TryDecideAsync(Guid id, string status, string reason, string reviewer, DateTimeOffset at,
        Func<Task<bool>> record, CancellationToken ct);

    // Used by /readyz. True when the store can serve requests now.
    Task<bool> IsReadyAsync(CancellationToken ct);
}

// Applications live in memory and are lost when the pod restarts (used when DATABASE_HOST is not set).
// One lock guards everything; the work inside it is tiny, so it is never a bottleneck here.
public sealed class MemoryApplicationStore : IApplicationStore
{
    // Stops the in-memory queue from growing without limit.
    public const int MaxApplications = 10_000;

    private readonly object _lock = new();
    private readonly Dictionary<Guid, Application> _items = new();

    public Task<bool> TryAddAsync(Application app, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_items.Count >= MaxApplications) return Task.FromResult(false);
            _items[app.Id] = app;
            return Task.FromResult(true);
        }
    }

    public Task<Application?> GetAsync(Guid id, CancellationToken ct)
    {
        lock (_lock) return Task.FromResult(_items.GetValueOrDefault(id));
    }

    public Task<List<Application>> ListAsync(string status, CancellationToken ct)
    {
        lock (_lock)
            return Task.FromResult(_items.Values.Where(a => a.Status == status).OrderBy(a => a.SubmittedAt).ToList());
    }

    // The check and the change happen under one lock. The audit call is made after the lock is released (never wait for
    // the network while holding it); if audit did not record the decision, it is put back as it was.
    public async Task<DecideResult> TryDecideAsync(Guid id, string status, string reason, string reviewer, DateTimeOffset at,
        Func<Task<bool>> record, CancellationToken ct)
    {
        Application? before;
        lock (_lock)
        {
            before = _items.GetValueOrDefault(id);
            if (before is null) return DecideResult.NotFound;
            if (before.Status != Statuses.Submitted) return DecideResult.AlreadyDecided;
            _items[id] = before with { Status = status, Reason = reason, DecidedBy = reviewer, DecidedAt = at };
        }

        bool recorded;
        try { recorded = await record(); }
        catch { recorded = false; }
        if (recorded) return DecideResult.Done;

        lock (_lock) _items[id] = before;
        return DecideResult.NotRecorded;
    }

    public Task<bool> IsReadyAsync(CancellationToken ct) => Task.FromResult(true);
}
