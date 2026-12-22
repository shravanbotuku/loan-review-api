using System.Net.Http.Json;

namespace LoanReview.Api;

// ---- The two services this API calls (both in the same namespace, see the README) ----

// POST /v1/score on decision-engine. Only what scoring needs is sent (our application id and the loan terms): no name, no email.
public sealed record ScoreRequest(string ApplicationId, long Amount, int TermMonths, string Purpose);
// Score is 0-100; Recommendation is "approve", "reject" or "manual-review". Contract: decision-engine openapi.yaml.
public sealed record ScoreResult(string ApplicationId, int Score, string Recommendation, string Reason);

// POST /v1/events on audit. EventId is a key chosen by us: sending the same event twice
// (a retry) must not create two records, so audit stores each EventId once.
public sealed record AuditEvent(Guid EventId, string Who, string Action, Guid ApplicationId, DateTimeOffset At, string? Reason);

public interface IScorer
{
    // Null means "no score available" (service down, bad answer). The caller carries on without one.
    Task<ScoreResult?> ScoreAsync(ScoreRequest request, CancellationToken ct);
}

public interface IAuditSink
{
    // True only when audit accepted the event.
    Task<bool> RecordAsync(AuditEvent audit, CancellationToken ct);

    // The events of one application, in the order audit stored them, for the staff detail page.
    // Null means "could not be read" (service down, bad answer); an empty list means "none yet".
    Task<IReadOnlyList<AuditEvent>?> ListAsync(Guid applicationId, CancellationToken ct);
}

// ---- One HTTP client for both calls: short timeout, a few retries, request id passed on ----

public sealed class DownstreamClient(
    string target, HttpClient http, Metrics metrics, ILogger log, IHttpContextAccessor context)
{
    // At most 2 retries (3 tries in all), and only for calls that are safe to repeat.
    private const int MaxRetries = 2;

    // Wait before retry n is n times this. A property so tests can make it zero.
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(100);

    // Returns the last response, or null if no try got an answer at all (timeout, connection refused).
    // A 5xx answer is retried; a 4xx answer is not (repeating a bad request does not fix it).
    // The caller disposes the response.
    public Task<HttpResponseMessage?> PostJsonAsync(string path, object body, bool idempotent, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, path, body, idempotent, ct);

    // Same rules for a GET (no body). A GET never changes anything, so retrying is always safe;
    // the caller still chooses, because a page that is waiting for the answer should not wait for retries.
    public Task<HttpResponseMessage?> GetAsync(string path, bool idempotent, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, path, null, idempotent, ct);

    private async Task<HttpResponseMessage?> SendAsync(HttpMethod method, string path, object? body, bool idempotent, CancellationToken ct)
    {
        var requestId = context.HttpContext?.Items["RequestId"] as string;
        var tries = idempotent ? 1 + MaxRetries : 1; // a call that is not safe to repeat gets one try

        for (var attempt = 1; attempt <= tries; attempt++)
        {
            HttpResponseMessage? response = null;
            string outcome;
            try
            {
                using var request = new HttpRequestMessage(method, path);
                if (body is not null) request.Content = JsonContent.Create(body);
                if (requestId is not null) request.Headers.Add("X-Request-Id", requestId);
                response = await http.SendAsync(request, ct); // http.Timeout limits each try
                outcome = (int)response.StatusCode >= 500 ? "server_error" : "answered";
            }
            // A timeout surfaces as TaskCanceledException. If our own caller cancelled, stop instead of retrying.
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                outcome = "no_answer";
            }

            metrics.Add("outbound_requests_total", 1, ("target", target), ("outcome", outcome));
            if (outcome == "answered" || attempt == tries) return response; // done, or out of tries

            log.LogWarning("call to {Target} failed ({Outcome}), try {Attempt} of {Tries}", target, outcome, attempt, tries);
            response?.Dispose();
            await Task.Delay(RetryDelay * attempt, ct);
        }
        return null; // not reached; keeps the compiler happy
    }
}

// ---- Real implementations (used when the service's URL is set) ----

public sealed class HttpScorer(DownstreamClient client) : IScorer
{
    public async Task<ScoreResult?> ScoreAsync(ScoreRequest request, CancellationToken ct)
    {
        // Scoring is a pure calculation, so repeating it is safe.
        using var response = await client.PostJsonAsync("/v1/score", request, idempotent: true, ct);
        if (response is null || !response.IsSuccessStatusCode) return null;
        try
        {
            return await response.Content.ReadFromJsonAsync<ScoreResult>(ct);
        }
        catch (System.Text.Json.JsonException)
        {
            return null; // an answer we cannot read is the same as no answer
        }
    }
}

public sealed class HttpAuditSink(DownstreamClient client) : IAuditSink
{
    public async Task<bool> RecordAsync(AuditEvent audit, CancellationToken ct)
    {
        // Safe to repeat because audit stores each EventId once.
        using var response = await client.PostJsonAsync("/v1/events", audit, idempotent: true, ct);
        return response is not null && response.IsSuccessStatusCode;
    }

    public async Task<IReadOnlyList<AuditEvent>?> ListAsync(Guid applicationId, CancellationToken ct)
    {
        // One try only (idempotent: false): the staff page is waiting, and a reload is the retry.
        using var response = await client.GetAsync($"/v1/events?applicationId={applicationId}", idempotent: false, ct);
        if (response is null || !response.IsSuccessStatusCode) return null;
        try
        {
            return await response.Content.ReadFromJsonAsync<List<AuditEvent>>(ct);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}

// ---- Stand-ins for phase 1, when decision-engine or audit are not running ----

public sealed class StubScorer : IScorer
{
    // Always the same answer: a person looks at every application.
    public Task<ScoreResult?> ScoreAsync(ScoreRequest request, CancellationToken ct) =>
        Task.FromResult<ScoreResult?>(new ScoreResult(request.ApplicationId, 50, "manual-review", "stand-in: decision-engine not configured"));
}

public sealed class StubAuditSink(ILogger<StubAuditSink> log) : IAuditSink
{
    public Task<bool> RecordAsync(AuditEvent audit, CancellationToken ct)
    {
        log.LogInformation("audit stub: {Action} {ApplicationId}", audit.Action, audit.ApplicationId);
        return Task.FromResult(true);
    }

    // The stand-in keeps nothing, so there is never a trail to show.
    public Task<IReadOnlyList<AuditEvent>?> ListAsync(Guid applicationId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AuditEvent>?>(Array.Empty<AuditEvent>());
}
