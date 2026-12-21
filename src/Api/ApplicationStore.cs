namespace LoanReview.Api;

// Phase 1: applications live in memory and are lost when the pod restarts.
// Phase 2 replaces this class with PostgreSQL tables (applications, decisions).
// One lock guards everything; the work inside it is tiny, so it is never a bottleneck here.
public sealed class ApplicationStore
{
    // Stops the in-memory queue from growing without limit.
    public const int MaxApplications = 10_000;

    private readonly object _lock = new();
    private readonly Dictionary<Guid, Application> _items = new();

    public bool TryAdd(Application app)
    {
        lock (_lock)
        {
            if (_items.Count >= MaxApplications) return false;
            _items[app.Id] = app;
            return true;
        }
    }

    public Application? Get(Guid id)
    {
        lock (_lock) return _items.GetValueOrDefault(id);
    }

    // The queue: oldest first, so staff work through it in order.
    public List<Application> List(string status)
    {
        lock (_lock)
            return _items.Values.Where(a => a.Status == status).OrderBy(a => a.SubmittedAt).ToList();
    }

    public enum DecideResult { Done, NotFound, AlreadyDecided }

    // Records a decision, but only if the application is still "submitted".
    // The check and the change happen under one lock, so two reviewers cannot both decide.
    public DecideResult TryDecide(Guid id, string status, string reason, string reviewer, DateTimeOffset at, out Application? before)
    {
        lock (_lock)
        {
            before = _items.GetValueOrDefault(id);
            if (before is null) return DecideResult.NotFound;
            if (before.Status != Statuses.Submitted) return DecideResult.AlreadyDecided;
            _items[id] = before with { Status = status, Reason = reason, DecidedBy = reviewer, DecidedAt = at };
            return DecideResult.Done;
        }
    }

    // Puts an application back as it was before TryDecide. Used when the audit record could not be written:
    // a decision without an audit record must not stand.
    public void Restore(Application before)
    {
        lock (_lock) _items[before.Id] = before;
    }
}
