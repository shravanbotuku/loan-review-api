using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using LoanReview.Api;

namespace Api.Tests;

// The staff web pages. Plain HTML in, plain HTML out, so these tests read the text of the pages.
public class StaffUiTests
{
    private const string Hostile = "<script>alert(1)</script>";

    private static async Task<Guid> Submit(TestApp t, string name = "Test Person", string purpose = "home improvement")
    {
        var response = await t.Client.PostAsJsonAsync("/internal/v1/applications", new
        {
            applicant = new { name, email = "test.person@example.com" },
            amount = 2_500_000,
            termMonths = 36,
            purpose,
        });
        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("applicationId").GetGuid();
    }

    private static Task<HttpResponseMessage> Decide(TestApp t, Guid id, string? decision, string reviewer, string reason, Action<HttpRequestMessage>? tweak = null)
    {
        var fields = new Dictionary<string, string> { ["reviewer"] = reviewer, ["reason"] = reason };
        if (decision is not null) fields["decision"] = decision;
        var request = new HttpRequestMessage(HttpMethod.Post, $"/staff/applications/{id}/decision") { Content = new FormUrlEncodedContent(fields) };
        tweak?.Invoke(request);
        return t.Client.SendAsync(request);
    }

    [Fact]
    public async Task The_queue_shows_a_clear_message_when_it_is_empty()
    {
        using var t = new TestApp();
        var response = await t.Client.GetAsync("/staff");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.StartsWith("text/html", response.Content.Headers.ContentType!.ToString());
        Assert.Contains("No applications are waiting for review", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_queue_lists_an_application_with_dollars_term_score_and_recommendation()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        var html = await t.Client.GetStringAsync("/staff");
        Assert.Contains("$25,000.00", html);
        Assert.Contains("36 months", html);
        Assert.Contains("72 / 100", html);
        Assert.Contains(">Approve</span>", html); // the fake scorer recommends "approve"
        Assert.Contains($"/staff/applications/{id}", html);
        Assert.Contains("home improvement", html);
    }

    [Fact]
    public async Task The_status_filter_shows_decided_applications_and_ignores_unknown_values()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        await Decide(t, id, "approved", "reviewer-1", "income verified");

        Assert.Contains("No applications are waiting", await t.Client.GetStringAsync("/staff?status=submitted"));
        var approved = await t.Client.GetStringAsync("/staff?status=approved");
        Assert.Contains("Test Person", approved);
        Assert.Contains("reviewer-1", approved);
        Assert.Contains("No rejected applications yet", await t.Client.GetStringAsync("/staff?status=rejected"));
        // Not a known status: falls back to the default list, and the value is never echoed.
        var odd = await t.Client.GetStringAsync("/staff?status=%3Cscript%3E");
        Assert.DoesNotContain("<script>", odd);
        Assert.Contains("No applications are waiting", odd);
    }

    [Fact]
    public async Task Text_from_applicants_and_the_audit_trail_is_escaped_everywhere()
    {
        using var t = new TestApp();
        var id = await Submit(t, name: Hostile, purpose: "<img src=x onerror=alert(2)>");
        t.Audit.Events.Add(new AuditEvent(Guid.NewGuid(), "<b>mallory</b>", "submitted", id, DateTimeOffset.UtcNow, "\"><script>alert(3)</script>"));

        var queue = await t.Client.GetStringAsync("/staff");
        var detail = await t.Client.GetStringAsync($"/staff/applications/{id}");
        foreach (var html in new[] { queue, detail })
        {
            Assert.DoesNotContain("<script", html);
            Assert.DoesNotContain("<img", html);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
        }
        Assert.Contains("&lt;b&gt;mallory&lt;/b&gt;", detail);
        Assert.DoesNotContain("<b>mallory", detail);
    }

    [Fact]
    public async Task Text_from_a_reviewer_is_escaped_when_the_form_is_shown_again()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        var response = await Decide(t, id, "approved", "\"><script>alert(4)</script>", ""); // reason missing, so the form comes back
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain("<script>alert(4)", html);
        Assert.Contains("&quot;&gt;&lt;script&gt;alert(4)", html);
    }

    [Fact]
    public async Task Pages_carry_a_strict_content_security_policy_and_use_no_inline_code()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        foreach (var path in new[] { "/staff", $"/staff/applications/{id}", "/staff/assets/staff.css" })
        {
            var response = await t.Client.GetAsync(path);
            var csp = response.Headers.GetValues("Content-Security-Policy").Single();
            Assert.Contains("default-src \'none\'", csp);
            Assert.DoesNotContain("unsafe", csp);
            Assert.Equal("nosniff", response.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("DENY", response.Headers.GetValues("X-Frame-Options").Single());
        }
        var html = await t.Client.GetStringAsync($"/staff/applications/{id}");
        Assert.DoesNotContain("<script", html);
        Assert.DoesNotContain(" style=", html);
        Assert.DoesNotContain(" onclick=", html);
        // The JSON API is not part of the UI and gets none of these headers.
        Assert.False((await t.Client.GetAsync("/v1/applications")).Headers.Contains("Content-Security-Policy"));
    }

    [Fact]
    public async Task The_stylesheet_is_served_and_the_root_redirects_to_the_queue()
    {
        using var t = new TestApp();
        var css = await t.Client.GetAsync("/staff/assets/staff.css");
        Assert.Equal("text/css", css.Content.Headers.ContentType!.MediaType);
        Assert.Contains("prefers-color-scheme: dark", await css.Content.ReadAsStringAsync());

        var root = await t.Client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Redirect, root.StatusCode);
        Assert.Equal("/staff", root.Headers.Location!.OriginalString);
    }

    [Fact]
    public async Task An_unknown_application_gets_a_404_page()
    {
        using var t = new TestApp();
        var response = await t.Client.GetAsync($"/staff/applications/{Guid.NewGuid()}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("Application not found", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_detail_page_shows_the_application_the_score_and_the_audit_trail()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        t.Audit.Events.Add(new AuditEvent(Guid.NewGuid(), "system", "submitted", id, DateTimeOffset.UtcNow, null));
        var html = await t.Client.GetStringAsync($"/staff/applications/{id}");
        Assert.Contains("test.person@example.com", html);
        Assert.Contains("72 / 100", html);
        Assert.Contains("Audit trail", html);
        Assert.Contains(">system<", html);
        Assert.Contains("<button type=\"submit\" name=\"decision\" value=\"approved\"", html);
    }

    [Fact]
    public async Task The_detail_page_says_so_when_there_is_no_score_or_the_audit_trail_cannot_be_read()
    {
        using var t = new TestApp();
        t.Scorer.Answer = null;
        t.Audit.ListFails = true;
        var id = await Submit(t);
        var html = await t.Client.GetStringAsync($"/staff/applications/{id}");
        Assert.Contains("No score", html);
        Assert.Contains("audit trail cannot be read right now", html);
    }

    [Fact]
    public async Task Approving_redirects_to_the_detail_page_which_shows_the_decision()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        var response = await Decide(t, id, "approved", "reviewer-1", "income verified");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal($"/staff/applications/{id}?saved=approved", response.Headers.Location!.OriginalString);

        var html = await t.Client.GetStringAsync(response.Headers.Location.OriginalString);
        Assert.Contains("Application approved. The decision was recorded in the audit trail.", html);
        Assert.Contains("income verified", html);
        Assert.Contains("reviewer-1", html);
        Assert.DoesNotContain("<form", html); // decided: no form any more
        Assert.Equal("approved", t.Audit.Events.Single(e => e.ApplicationId == id && e.Action == "approved").Action);
    }

    [Fact]
    public async Task Rejecting_works_and_the_success_banner_is_not_shown_when_it_does_not_match()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        await Decide(t, id, "rejected", "reviewer-2", "income too low");
        var lie = await t.Client.GetStringAsync($"/staff/applications/{id}?saved=approved");
        Assert.DoesNotContain("Application approved", lie);
        Assert.Contains("Rejected", lie);
    }

    [Fact]
    public async Task A_missing_reason_or_reviewer_is_refused_with_messages_next_to_the_fields()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        var response = await Decide(t, id, "approved", "", "   ");
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("id=\"reviewer-error\"", html);
        Assert.Contains("id=\"reason-error\"", html);
        Assert.Contains("aria-invalid=\"true\"", html);
        Assert.DoesNotContain(t.Audit.Events, e => e.Action == "approved");
        Assert.Equal("submitted", (await t.Client.GetFromJsonAsync<JsonElement>($"/internal/v1/applications/{id}/status")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_reason_over_500_characters_is_refused_but_exactly_500_with_form_line_breaks_is_fine()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        var tooLong = await Decide(t, id, "approved", "reviewer-1", new string('x', 501));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Contains("at most 500 characters", await tooLong.Content.ReadAsStringAsync());

        // 250 line breaks sent as CR LF count as 250 characters in the browser form, so 500 characters in all.
        var ok = await Decide(t, id, "approved", "reviewer-1", string.Concat(Enumerable.Repeat("a\r\n", 250)));
        Assert.Equal(HttpStatusCode.Redirect, ok.StatusCode);
    }

    [Fact]
    public async Task A_missing_decision_value_is_refused()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        var response = await Decide(t, id, "maybe", "reviewer-1", "unsure");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("Choose Approve or Reject", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Deciding_twice_shows_a_409_page_that_says_who_decided_first()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        await Decide(t, id, "approved", "reviewer-1", "income verified");

        var second = await Decide(t, id, "rejected", "reviewer-2", "second thoughts");
        var html = await second.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Contains("This application was already approved by reviewer-1. Your decision was not saved.", html);
        Assert.Contains("role=\"alert\"", html);
    }

    [Fact]
    public async Task When_audit_is_down_the_page_says_nothing_was_saved_keeps_the_text_and_returns_503()
    {
        using var t = new TestApp();
        var id = await Submit(t);
        t.Audit.Succeeds = false;

        var response = await Decide(t, id, "approved", "reviewer-1", "income verified");
        var html = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("audit service is unavailable. Nothing was changed", html);
        Assert.Contains("income verified", html); // what the reviewer typed is still in the form
        Assert.Contains("<form", html);

        // And it really was undone: after audit comes back the same application can be decided.
        t.Audit.Succeeds = true;
        Assert.Equal(HttpStatusCode.Redirect, (await Decide(t, id, "approved", "reviewer-1", "income verified")).StatusCode);
    }

    [Fact]
    public async Task A_form_post_from_another_site_is_refused()
    {
        using var t = new TestApp();
        var id = await Submit(t);

        var crossSite = await Decide(t, id, "approved", "reviewer-1", "x", r => r.Headers.Add("Sec-Fetch-Site", "cross-site"));
        Assert.Equal(HttpStatusCode.Forbidden, crossSite.StatusCode);

        var foreignOrigin = await Decide(t, id, "approved", "reviewer-1", "x", r => r.Headers.Add("Origin", "https://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, foreignOrigin.StatusCode);

        // Our own page (same origin) is fine, whatever the scheme: the load balancer may speak https to the browser.
        var own = await Decide(t, id, "approved", "reviewer-1", "x", r => r.Headers.Add("Origin", "https://localhost"));
        Assert.Equal(HttpStatusCode.Redirect, own.StatusCode);
    }

    [Fact]
    public async Task Deciding_on_an_unknown_application_gets_a_404_page()
    {
        using var t = new TestApp();
        var response = await Decide(t, Guid.NewGuid(), "approved", "reviewer-1", "x");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
