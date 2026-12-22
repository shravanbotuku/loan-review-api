namespace LoanReview.Api;

public enum DecisionKind { Saved, Invalid, NotFound, AlreadyDecided, AuditUnavailable }

// The result of trying to decide. Error is the text for the reviewer; null when Saved.
public sealed record DecisionOutcome(DecisionKind Kind, string? Error = null);

// The one place where an approve or reject happens. The JSON endpoint and the staff pages both call it,
// so they cannot disagree about the rules.
public static class Decisions
{
    public static async Task<DecisionOutcome> DecideAsync(
        Guid id, DecisionRequest? body, ApplicationStore store, IAuditSink audit, Metrics metrics, ILogger log)
    {
        var error = Validation.CheckDecision(body);
        if (error is not null) return new DecisionOutcome(DecisionKind.Invalid, error);

        var now = DateTimeOffset.UtcNow;
        var result = store.TryDecide(id, body!.Decision!, body.Reason!.Trim(), body.Reviewer!.Trim(), now, out var before);
        if (result == ApplicationStore.DecideResult.NotFound)
            return new DecisionOutcome(DecisionKind.NotFound, "application not found");
        if (result == ApplicationStore.DecideResult.AlreadyDecided)
            return new DecisionOutcome(DecisionKind.AlreadyDecided, "application was already decided");

        // The decision stands only if audit has recorded who decided what. Otherwise undo it.
        // CancellationToken.None: if the client hangs up now, we still finish the audit call
        // (it is limited by its own timeouts), so a decision is never left half done.
        var recorded = await audit.RecordAsync(
            new AuditEvent(Guid.NewGuid(), body.Reviewer.Trim(), body.Decision!, id, now, body.Reason.Trim()),
            CancellationToken.None);
        if (!recorded)
        {
            store.Restore(before!);
            log.LogError("decision for {ApplicationId} undone: audit did not record it", id);
            return new DecisionOutcome(DecisionKind.AuditUnavailable, "decision not saved: audit service unavailable, try again");
        }

        metrics.Add("decisions_total", 1, ("decision", body.Decision!));
        log.LogInformation("application {ApplicationId} {Decision}", id, body.Decision);
        return new DecisionOutcome(DecisionKind.Saved);
    }
}
