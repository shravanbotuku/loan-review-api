namespace LoanReview.Api;

public enum DecisionKind { Saved, Invalid, NotFound, AlreadyDecided, AuditUnavailable, Busy }

// The result of trying to decide. Error is the text for the reviewer; null when Saved.
public sealed record DecisionOutcome(DecisionKind Kind, string? Error = null);

// The one place where an approve or reject happens. The JSON endpoint and the staff pages both call it,
// so they cannot disagree about the rules.
public static class Decisions
{
    // The whole audit call (all tries) must finish within this time. With PostgreSQL the store holds a database
    // connection and a lock on the application while it waits, so the wait must be short. It stays under the
    // 10 second command timeout that another reviewer waiting for the same application is subject to.
    public static readonly TimeSpan AuditTimeLimit = TimeSpan.FromSeconds(8);

    public static async Task<DecisionOutcome> DecideAsync(
        Guid id, DecisionRequest? body, IApplicationStore store, IAuditSink audit, Metrics metrics, ILogger log)
    {
        var error = Validation.CheckDecision(body);
        if (error is not null) return new DecisionOutcome(DecisionKind.Invalid, error);

        var now = DateTimeOffset.UtcNow;
        var auditEvent = new AuditEvent(Guid.NewGuid(), body!.Reviewer!.Trim(), body.Decision!, id, now, body.Reason!.Trim());

        // The decision stands only if audit has recorded who decided what. The store calls this while the decision
        // is not final yet, and undoes the decision if it answers false (or fails). Nothing here uses the request's
        // cancellation token: if the client hangs up now, the audit call is still limited by AuditTimeLimit.
        async Task<bool> Record()
        {
            using var limit = new CancellationTokenSource(AuditTimeLimit);
            try { return await audit.RecordAsync(auditEvent, limit.Token); }
            catch (OperationCanceledException) { return false; } // ran out of time
        }

        var result = await store.TryDecideAsync(id, body.Decision!, body.Reason!.Trim(), body.Reviewer!.Trim(), now, Record, CancellationToken.None);
        switch (result)
        {
            case DecideResult.NotFound:
                return new DecisionOutcome(DecisionKind.NotFound, "application not found");
            case DecideResult.AlreadyDecided:
                return new DecisionOutcome(DecisionKind.AlreadyDecided, "application was already decided");
            case DecideResult.Busy:
                return new DecisionOutcome(DecisionKind.Busy, "another decision for this application is in progress, try again");
            case DecideResult.NotRecorded:
                log.LogError("decision for {ApplicationId} undone: audit did not record it", id);
                return new DecisionOutcome(DecisionKind.AuditUnavailable, "decision not saved: audit service unavailable, try again");
        }

        metrics.Add("decisions_total", 1, ("decision", body.Decision!));
        log.LogInformation("application {ApplicationId} {Decision}", id, body.Decision);
        return new DecisionOutcome(DecisionKind.Saved);
    }
}
