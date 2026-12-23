namespace LoanReview.Api;

public static class Endpoints
{
    public static void Map(WebApplication app)
    {
        // ---- Probes and metrics ----
        // Liveness: the process answers. It never looks at the database, because restarting the pod
        // would not fix a database problem. Readiness: this service can serve, which includes its own
        // database (always true for the in-memory store). Neither calls decision-engine or audit,
        // so one of them being down never takes the review queue out of service.
        app.MapGet("/healthz", () => Results.Text("ok"));
        app.MapGet("/readyz", async (IApplicationStore store, CancellationToken ct) =>
            await store.IsReadyAsync(ct) ? Results.Text("ok") : Results.Text("database not ready", statusCode: 503));
        app.MapGet("/metrics", (Metrics metrics) => Results.Text(metrics.Render(), "text/plain; version=0.0.4"));

        // ---- Between services: loan-portal calls these. The ingress never routes /internal. ----

        // Submit an application. 202 = accepted for review; a person decides later.
        app.MapPost("/internal/v1/applications", async Task<IResult> (
            SubmitRequest? body, IApplicationStore store, IScorer scorer, IAuditSink audit,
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

            if (!await store.TryAddAsync(application, ct))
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
        app.MapGet("/internal/v1/applications/{id:guid}/status", async Task<IResult> (Guid id, IApplicationStore store, CancellationToken ct) =>
        {
            var application = await store.GetAsync(id, ct);
            return application is null
                ? Results.NotFound(new ErrorResponse("application not found"))
                : Results.Ok(new StatusResponse(application.Id, application.Status, application.DecidedAt, application.Reason));
        });

        // ---- For staff (reached through the ingress, over the VPN) ----

        // The review queue. By default the applications waiting for a decision; ?status= shows the others.
        app.MapGet("/v1/applications", async Task<IResult> (string? status, IApplicationStore store, CancellationToken ct) =>
        {
            status ??= Statuses.Submitted;
            if (!Statuses.IsKnown(status))
                return Results.BadRequest(new ErrorResponse("status must be submitted, approved or rejected"));
            return Results.Ok(new { items = await store.ListAsync(status, ct) });
        });

        // One application, in full.
        app.MapGet("/v1/applications/{id:guid}", async Task<IResult> (Guid id, IApplicationStore store, CancellationToken ct) =>
        {
            var application = await store.GetAsync(id, ct);
            return application is null
                ? Results.NotFound(new ErrorResponse("application not found"))
                : Results.Ok(application);
        });

        // Approve or reject, with a reason. The rules live in Decisions.DecideAsync (the staff pages use it too).
        app.MapPost("/v1/applications/{id:guid}/decision", async Task<IResult> (
            Guid id, DecisionRequest? body, IApplicationStore store, IAuditSink audit,
            Metrics metrics, ILogger<Program> log, CancellationToken ct) =>
        {
            var outcome = await Decisions.DecideAsync(id, body, store, audit, metrics, log);
            return outcome.Kind switch
            {
                DecisionKind.Saved => Results.Ok(await store.GetAsync(id, ct)),
                DecisionKind.Invalid => Results.BadRequest(new ErrorResponse(outcome.Error!)),
                DecisionKind.NotFound => Results.NotFound(new ErrorResponse(outcome.Error!)),
                DecisionKind.AlreadyDecided => Results.Conflict(new ErrorResponse(outcome.Error!)),
                _ => Results.Json(new ErrorResponse(outcome.Error!), statusCode: 503), // audit unavailable
            };
        });

        // ---- The staff web pages (same port, same staff-only exposure) ----
        StaffUi.Map(app);
    }
}
