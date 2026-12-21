namespace LoanReview.Api;

public static class Endpoints
{
    public static void Map(WebApplication app)
    {
        // ---- Probes and metrics ----
        // Liveness: the process answers. Readiness: this service can serve. Neither calls decision-engine
        // or audit, so one of them being down never takes the review queue out of service.
        app.MapGet("/healthz", () => Results.Text("ok"));
        app.MapGet("/readyz", () => Results.Text("ok"));
        app.MapGet("/metrics", (Metrics metrics) => Results.Text(metrics.Render(), "text/plain; version=0.0.4"));

        // ---- Between services: loan-portal calls these. The ingress never routes /internal. ----

        // Submit an application. 202 = accepted for review; a person decides later.
        app.MapPost("/internal/v1/applications", async Task<IResult> (
            SubmitRequest? body, ApplicationStore store, IScorer scorer, IAuditSink audit,
            Metrics metrics, ILogger<Program> log, CancellationToken ct) =>
        {
            var error = Validation.CheckSubmit(body);
            if (error is not null) return Results.BadRequest(new ErrorResponse(error));

            // The score is advice for the reviewer. If decision-engine is down we still accept the application.
            var id = Guid.NewGuid();
            var score = await scorer.ScoreAsync(new ScoreRequest(id.ToString(), body!.Amount!.Value, body.TermMonths!.Value, body.Purpose!.Trim()), ct);

            var now = DateTimeOffset.UtcNow;
            var application = new Application(
                id,
                new Applicant(body.Applicant!.Name!.Trim(), body.Applicant.Email!.Trim()),
                body.Amount.Value, body.TermMonths.Value, body.Purpose.Trim(),
                Statuses.Submitted, now,
                score?.Score, score?.Recommendation,
                DecidedAt: null, Reason: null, DecidedBy: null);

            if (!store.TryAdd(application))
                return Results.Json(new ErrorResponse("review queue is full, try again later"), statusCode: 503);

            // Best effort: a missing "submitted" event is logged but does not fail the submission.
            // (A decision, below, is different: it must be audited or it does not happen.)
            var recorded = await audit.RecordAsync(
                new AuditEvent(Guid.NewGuid(), "system", "submitted", application.Id, now, null), ct);
            if (!recorded) log.LogWarning("audit event 'submitted' not recorded for {ApplicationId}", application.Id);

            metrics.Add("applications_submitted_total");
            log.LogInformation("application {ApplicationId} submitted", application.Id);
            return Results.Accepted($"/internal/v1/applications/{application.Id}/status",
                new { applicationId = application.Id });
        });

        // Status of one application, for status-api.
        app.MapGet("/internal/v1/applications/{id:guid}/status", (Guid id, ApplicationStore store) =>
        {
            var application = store.Get(id);
            return application is null
                ? Results.NotFound(new ErrorResponse("application not found"))
                : Results.Ok(new StatusResponse(application.Id, application.Status, application.DecidedAt, application.Reason));
        });

        // ---- For staff (reached through the ingress, over the VPN) ----

        // The review queue. By default the applications waiting for a decision; ?status= shows the others.
        app.MapGet("/v1/applications", (string? status, ApplicationStore store) =>
        {
            status ??= Statuses.Submitted;
            if (!Statuses.IsKnown(status))
                return Results.BadRequest(new ErrorResponse("status must be submitted, approved or rejected"));
            return Results.Ok(new { items = store.List(status) });
        });

        // One application, in full.
        app.MapGet("/v1/applications/{id:guid}", (Guid id, ApplicationStore store) =>
        {
            var application = store.Get(id);
            return application is null
                ? Results.NotFound(new ErrorResponse("application not found"))
                : Results.Ok(application);
        });

        // Approve or reject, with a reason.
        app.MapPost("/v1/applications/{id:guid}/decision", async Task<IResult> (
            Guid id, DecisionRequest? body, ApplicationStore store, IAuditSink audit,
            Metrics metrics, ILogger<Program> log) =>
        {
            var error = Validation.CheckDecision(body);
            if (error is not null) return Results.BadRequest(new ErrorResponse(error));

            var now = DateTimeOffset.UtcNow;
            var result = store.TryDecide(id, body!.Decision!, body.Reason!.Trim(), body.Reviewer!.Trim(), now, out var before);
            if (result == ApplicationStore.DecideResult.NotFound)
                return Results.NotFound(new ErrorResponse("application not found"));
            if (result == ApplicationStore.DecideResult.AlreadyDecided)
                return Results.Conflict(new ErrorResponse("application was already decided"));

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
                return Results.Json(new ErrorResponse("decision not saved: audit service unavailable, try again"), statusCode: 503);
            }

            metrics.Add("decisions_total", 1, ("decision", body.Decision!));
            log.LogInformation("application {ApplicationId} {Decision}", id, body.Decision);
            return Results.Ok(store.Get(id));
        });
    }
}
