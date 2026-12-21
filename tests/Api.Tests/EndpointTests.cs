using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LoanReview.Api;

namespace Api.Tests;

public class EndpointTests
{
    private static async Task<Guid> Submit(TestApp t)
    {
        var response = await t.Client.PostAsJsonAsync("/internal/v1/applications", TestApp.ValidApplication);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("applicationId").GetGuid();
    }

    [Fact]
    public async Task A_submitted_application_shows_in_the_queue_and_in_its_status()
    {
        using var t = new TestApp();
        var id = await Submit(t);

        var status = await t.Client.GetFromJsonAsync<JsonElement>($"/internal/v1/applications/{id}/status");
        Assert.Equal("submitted", status.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("decidedAt").ValueKind);

        var queue = await t.Client.GetFromJsonAsync<JsonElement>("/v1/applications");
        Assert.Equal(id, queue.GetProperty("items")[0].GetProperty("id").GetGuid());
        Assert.Equal(72, queue.GetProperty("items")[0].GetProperty("score").GetInt32());
    }

    [Fact]
    public async Task An_application_is_still_accepted_when_scoring_is_unavailable()
    {
        using var t = new TestApp();
        t.Scorer.Answer = null; // decision-engine is down
        await Submit(t);
    }

    [Fact]
    public async Task A_bad_application_gets_400_and_unreadable_json_gets_400()
    {
        using var t = new TestApp();
        var invalid = await t.Client.PostAsJsonAsync("/internal/v1/applications", new { amount = -1 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var garbage = await t.Client.PostAsync("/internal/v1/applications",
            new StringContent("{ not json", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, garbage.StatusCode);
    }

    [Fact]
    public async Task A_decision_is_stored_audited_and_visible_in_the_status()
    {
        using var t = new TestApp();
        var id = await Submit(t);

        var response = await t.Client.PostAsJsonAsync($"/v1/applications/{id}/decision",
            new { decision = "approved", reason = "income verified", reviewer = "reviewer-1" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var status = await t.Client.GetFromJsonAsync<JsonElement>($"/internal/v1/applications/{id}/status");
        Assert.Equal("approved", status.GetProperty("status").GetString());
        Assert.Equal("income verified", status.GetProperty("reason").GetString());

        var audited = t.Audit.Events.Single(e => e.Action == "approved");
        Assert.Equal("reviewer-1", audited.Who);
        Assert.Equal(id, audited.ApplicationId);

        // A second decision on the same application is refused.
        var again = await t.Client.PostAsJsonAsync($"/v1/applications/{id}/decision",
            new { decision = "rejected", reason = "second thoughts", reviewer = "reviewer-2" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task A_decision_is_undone_when_audit_cannot_record_it()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        t.Audit.Succeeds = false;

        var response = await t.Client.PostAsJsonAsync($"/v1/applications/{id}/decision",
            new { decision = "rejected", reason = "too risky", reviewer = "reviewer-1" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);

        var status = await t.Client.GetFromJsonAsync<JsonElement>($"/internal/v1/applications/{id}/status");
        Assert.Equal("submitted", status.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Probes_and_metrics_work_without_any_other_service_and_requests_get_an_id()
    {
        using var t = new TestApp();
        t.Audit.Succeeds = false;
        t.Scorer.Answer = null;

        var ready = await t.Client.GetAsync("/readyz");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.True(ready.Headers.Contains("X-Request-Id"));

        var kept = new HttpRequestMessage(HttpMethod.Get, "/healthz");
        kept.Headers.Add("X-Request-Id", "abc-123");
        var health = await t.Client.SendAsync(kept);
        Assert.Equal("abc-123", health.Headers.GetValues("X-Request-Id").Single());

        var metrics = await t.Client.GetStringAsync("/metrics");
        Assert.Contains("http_requests_total{method=\"GET\",route=\"/readyz\",status=\"200\"} 1", metrics);
    }
}
