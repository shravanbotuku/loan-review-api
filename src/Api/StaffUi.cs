using System.Globalization;
using System.Net;
using System.Text;

namespace LoanReview.Api;

// The staff web pages: a queue, one application with its audit trail, and the approve/reject form.
// Plain server-rendered HTML, no JavaScript at all: the form is an ordinary HTML form, so the pages are easy to
// read, work with a strict Content-Security-Policy (nothing inline, nothing from another origin), and can be
// tested like any other endpoint. Every piece of text that came from outside goes through E() before it
// reaches the HTML. Applicant names, purposes, reasons and audit events are all untrusted input.
public static class StaffUi
{
    private const string Brand = "Fernbrook Lending"; // made-up lender name, shared with the synthetic customer site
    private const string PagePath = "/staff";

    public static void Map(WebApplication app)
    {
        // Security headers for every page of the staff UI (and the redirect from "/"). Not for the JSON API.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/" || context.Request.Path.StartsWithSegments(PagePath))
            {
                var h = context.Response.Headers;
                // Only our own origin may load anything; no inline scripts or styles, no frames, forms post back to us only.
                h.ContentSecurityPolicy = "default-src 'none'; style-src 'self'; form-action 'self'; base-uri 'none'; frame-ancestors 'none'";
                h.XContentTypeOptions = "nosniff";
                h["Referrer-Policy"] = "no-referrer";
                h["X-Frame-Options"] = "DENY";
                h["Cross-Origin-Opener-Policy"] = "same-origin";
                h["Cross-Origin-Resource-Policy"] = "same-origin";
                h.CacheControl = "no-store"; // pages show live data; the stylesheet handler below overrides this
            }
            await next();
        });

        app.MapGet("/", () => Results.Redirect(PagePath));

        app.MapGet("/staff/assets/staff.css", (HttpContext context) =>
        {
            // A small file: always fetch it fresh, so a new release never shows old styles.
            context.Response.Headers.CacheControl = "no-cache";
            return Results.Text(Css.Value.Value, "text/css; charset=utf-8");
        });

        // ---- The queue ----
        app.MapGet(PagePath, async Task<IResult> (string? status, IApplicationStore store, CancellationToken ct) =>
        {
            // An unknown filter value falls back to the default instead of showing an error page.
            if (!Statuses.IsKnown(status)) status = Statuses.Submitted;
            return Html(QueuePage(status!, await store.ListAsync(status!, ct)));
        });

        // ---- One application ----
        app.MapGet("/staff/applications/{id:guid}", async Task<IResult> (
            Guid id, string? saved, IApplicationStore store, IAuditSink audit, CancellationToken ct) =>
        {
            var application = await store.GetAsync(id, ct);
            if (application is null) return NotFoundPage();

            // The success banner comes from the redirect after a decision. It is only shown when it matches
            // the real status, so a hand-typed address cannot make the page say something untrue.
            var banner = saved is not null && saved == application.Status && saved != Statuses.Submitted
                ? new Banner(false, $"Application {saved}. The decision was recorded in the audit trail.")
                : null;
            return Html(await DetailPage(application, audit, ct, banner, form: null));
        });

        // ---- The decision form ----
        app.MapPost("/staff/applications/{id:guid}/decision", async Task<IResult> (
            Guid id, HttpContext context, IApplicationStore store, IAuditSink audit,
            Metrics metrics, ILogger<Program> log) =>
        {
            var ct = context.RequestAborted;

            // A page on another site could make a reviewer's browser post this form. Browsers say where a post
            // came from (Sec-Fetch-Site, Origin), so refuse posts that are not from our own pages.
            // A caller that sends neither header (curl) is not a browser being tricked, so it passes.
            if (!IsFromOwnPages(context.Request))
                return Html(MessagePage("Request refused", "This form can only be sent from the review console itself."), 403);

            if (!context.Request.HasFormContentType)
                return Html(MessagePage("Request refused", "The decision must be sent as a form."), 400);
            var posted = await context.Request.ReadFormAsync(ct);

            var decision = posted["decision"].ToString();
            var reviewer = posted["reviewer"].ToString().Trim();
            // Browsers count a line break as 1 character in the form's limit but send it as 2 (CR LF).
            // Normalise first so a 500-character answer that fits the form is not refused here.
            var reason = posted["reason"].ToString().Replace("\r\n", "\n").Trim();

            var application = await store.GetAsync(id, ct);
            if (application is null) return NotFoundPage();

            // Field by field, so each error can be shown next to its field.
            var errors = new Dictionary<string, string>();
            if (reviewer.Length == 0) errors["reviewer"] = "Enter your name.";
            else if (reviewer.Length > Validation.MaxReviewer) errors["reviewer"] = $"Use at most {Validation.MaxReviewer} characters.";
            if (reason.Length == 0) errors["reason"] = "Enter a reason for the decision.";
            else if (reason.Length > Validation.MaxReason) errors["reason"] = $"Use at most {Validation.MaxReason} characters.";
            if (decision is not (Statuses.Approved or Statuses.Rejected)) errors["decision"] = "Choose Approve or Reject.";

            var form = new FormState(reviewer, reason, errors);
            if (errors.Count > 0)
                return Html(await DetailPage(application, audit, ct, null, form), 400);

            // The same rules and the same audit-first behaviour as the JSON endpoint.
            var outcome = await Decisions.DecideAsync(id, new DecisionRequest(decision, reason, reviewer), store, audit, metrics, log);
            switch (outcome.Kind)
            {
                case DecisionKind.Saved:
                    // Redirect after post: a browser refresh then reloads the page instead of re-sending the form.
                    return Results.Redirect($"/staff/applications/{id}?saved={decision}", permanent: false, preserveMethod: false);

                case DecisionKind.AlreadyDecided:
                {
                    // Someone else got there first. Show the page as it is now, with the decision that stands.
                    var current = (await store.GetAsync(id, ct))!;
                    var who = current.DecidedBy is null ? "another reviewer" : E(current.DecidedBy);
                    var banner = new Banner(true, $"This application was already {current.Status} by {who}. Your decision was not saved.", Raw: true);
                    return Html(await DetailPage(current, audit, ct, banner, form: null), 409);
                }

                case DecisionKind.Busy:
                {
                    var banner = new Banner(true, "Another decision for this application is in progress. Nothing was changed. Try again in a moment.");
                    return Html(await DetailPage(application, audit, ct, banner, new FormState(reviewer, reason, new())), 503);
                }

                case DecisionKind.AuditUnavailable:
                {
                    // The decision was undone. Keep what the reviewer typed so they can just press the button again.
                    var banner = new Banner(true, "The decision was not saved because the audit service is unavailable. Nothing was changed. Try again in a moment.");
                    return Html(await DetailPage(application, audit, ct, banner, new FormState(reviewer, reason, new())), 503);
                }

                case DecisionKind.NotFound:
                    return NotFoundPage();

                default: // Invalid: the checks above should make this impossible; treat it as a plain error.
                    return Html(MessagePage("Decision refused", outcome.Error ?? "The decision was refused."), 400);
            }
        });
    }

    // ---------- Small helpers ----------

    // Escapes text for HTML, in element content and in quoted attribute values.
    internal static string E(string? text) => WebUtility.HtmlEncode(text ?? "");

    private static IResult Html(string html, int status = 200) =>
        Results.Text(html, "text/html; charset=utf-8", statusCode: status);

    private static IResult NotFoundPage() =>
        Html(MessagePage("Application not found", "There is no application with that id. It may have been lost when the service restarted (phase 1 keeps data in memory)."), 404);

    private static bool IsFromOwnPages(HttpRequest request)
    {
        var fetchSite = request.Headers["Sec-Fetch-Site"].ToString();
        if (fetchSite.Length > 0) return fetchSite is "same-origin" or "none";

        var origin = request.Headers.Origin.ToString();
        if (origin.Length == 0) return true;
        // Compare host and port only: behind the load balancer the browser sees https but this service sees http.
        return Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && string.Equals(uri.Authority, request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    private static string Dollars(long cents) => "$" + (cents / 100m).ToString("N2", CultureInfo.InvariantCulture);

    // A <time> element: machine-readable value for tools, plain UTC text for people. Only digits and fixed text, so no escaping needed.
    private static string At(DateTimeOffset when) =>
        $"<time datetime=\"{when.UtcDateTime:yyyy-MM-ddTHH:mm:ss'Z'}\">{when.UtcDateTime:yyyy-MM-dd HH:mm} UTC</time>";

    private static string Recommendation(string? value) => value switch
    {
        null => "<span class=\"muted\">No score</span>",
        "approve" => "<span class=\"badge b-good\">Approve</span>",
        "reject" => "<span class=\"badge b-bad\">Reject</span>",
        "manual-review" => "<span class=\"badge b-warn\">Manual review</span>",
        _ => $"<span class=\"badge\">{E(value)}</span>", // a value we do not know: show it as text
    };

    private static string StatusBadge(string status) => status switch
    {
        Statuses.Approved => "<span class=\"badge b-good\">Approved</span>",
        Statuses.Rejected => "<span class=\"badge b-bad\">Rejected</span>",
        _ => "<span class=\"badge b-warn\">Submitted</span>",
    };

    private sealed record Banner(bool IsError, string Text, bool Raw = false);
    private sealed record FormState(string Reviewer, string Reason, Dictionary<string, string> Errors);

    // ---------- Pages ----------

    // The frame around every page: header, navigation, footer with the known limit.
    private static string Layout(string title, string content, bool queueIsCurrent = false) => $$"""
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="color-scheme" content="light dark">
        <title>{{E(title)}} | {{Brand}} staff console</title>
        <link rel="stylesheet" href="/staff/assets/staff.css">
        </head>
        <body>
        <a class="skip" href="#main">Skip to content</a>
        <header class="site-header">
        <div class="wrap bar">
        <a class="brand" href="/staff">{{Brand}} <span>Staff console</span></a>
        <nav aria-label="Main"><a href="/staff"{{(queueIsCurrent ? " aria-current=\"page\"" : "")}}>Review queue</a></nav>
        </div>
        </header>
        <main id="main" class="wrap">
        {{content}}
        </main>
        <footer class="site-footer">
        <div class="wrap">
        <p>{{Brand}} is a made-up lender and every application here is synthetic demo data.</p>
        <p><strong>Known limit (phase 1):</strong> there is no staff login. Anyone who can reach this service can approve or reject;
        the only gate is the internal load balancer, reachable over the Client VPN.</p>
        </div>
        </footer>
        </body>
        </html>
        """;

    private static string MessagePage(string title, string message) =>
        Layout(title, $"""
            <h1>{E(title)}</h1>
            <p>{E(message)}</p>
            <p><a href="/staff">Back to the review queue</a></p>
            """);

    private static string QueuePage(string status, List<Application> items)
    {
        var tabs = new StringBuilder();
        foreach (var (value, label) in new[] { (Statuses.Submitted, "Submitted"), (Statuses.Approved, "Approved"), (Statuses.Rejected, "Rejected") })
            tabs.Append($"<a href=\"/staff?status={value}\"{(value == status ? " aria-current=\"page\"" : "")}>{label}</a>");

        var decided = status != Statuses.Submitted; // decided lists get one more column
        var body = new StringBuilder();
        if (items.Count == 0)
        {
            body.Append(status == Statuses.Submitted
                ? "<div class=\"empty\"><p><strong>No applications are waiting for review.</strong></p><p>New applications appear here a moment after a customer submits them.</p></div>"
                : $"<div class=\"empty\"><p><strong>No {E(status)} applications yet.</strong></p><p>Decisions you make on the Submitted tab show up here.</p></div>");
        }
        else
        {
            body.Append($"<p class=\"muted\">{items.Count} application{(items.Count == 1 ? "" : "s")}, oldest first.</p>");
            body.Append("<table class=\"queue\"><caption class=\"sr-only\">Applications</caption><thead><tr>");
            body.Append("<th scope=\"col\">Submitted</th><th scope=\"col\">Applicant</th><th scope=\"col\" class=\"num\">Amount</th>");
            body.Append("<th scope=\"col\" class=\"num\">Term</th><th scope=\"col\">Purpose</th><th scope=\"col\" class=\"num\">Score</th><th scope=\"col\">Recommendation</th>");
            if (decided) body.Append("<th scope=\"col\">Decided</th>");
            body.Append("</tr></thead><tbody>");
            foreach (var a in items)
            {
                body.Append($"<tr><td data-label=\"Submitted\">{At(a.SubmittedAt)}</td>");
                body.Append($"<td data-label=\"Applicant\"><a href=\"/staff/applications/{a.Id}\">{E(a.Applicant.Name)}</a><br><span class=\"muted\">{E(a.Applicant.Email)}</span></td>");
                body.Append($"<td data-label=\"Amount\" class=\"num\">{Dollars(a.Amount)}</td>");
                body.Append($"<td data-label=\"Term\" class=\"num\">{a.TermMonths} months</td>");
                body.Append($"<td data-label=\"Purpose\">{E(a.Purpose)}</td>");
                body.Append($"<td data-label=\"Score\" class=\"num\">{(a.Score is null ? "<span class=\"muted\">None</span>" : a.Score + " / 100")}</td>");
                body.Append($"<td data-label=\"Recommendation\">{Recommendation(a.Recommendation)}</td>");
                if (decided)
                    body.Append($"<td data-label=\"Decided\">{(a.DecidedAt is null ? "" : At(a.DecidedAt.Value))}<br><span class=\"muted\">by {E(a.DecidedBy)}</span></td>");
                body.Append("</tr>");
            }
            body.Append("</tbody></table>");
        }

        return Layout("Review queue", $$"""
            <h1>Review queue</h1>
            <nav class="filter" aria-label="Filter by status">{{tabs}}</nav>
            {{body}}
            """, queueIsCurrent: true);
    }

    private static async Task<string> DetailPage(
        Application a, IAuditSink audit, CancellationToken ct, Banner? banner, FormState? form)
    {
        var trail = await audit.ListAsync(a.Id, ct); // null = audit could not be read

        var bannerHtml = banner is null ? "" :
            $"<div class=\"notice {(banner.IsError ? "error\" role=\"alert" : "ok\" role=\"status")}\"><p>{(banner.Raw ? banner.Text : E(banner.Text))}</p></div>";

        var decisionHtml = a.Status == Statuses.Submitted
            ? DecisionForm(a, form)
            : $$"""
              <section aria-labelledby="h-decision">
              <h2 id="h-decision">Decision</h2>
              <dl>
              <dt>Status</dt><dd>{{StatusBadge(a.Status)}}</dd>
              <dt>Reason</dt><dd class="wrap-text">{{E(a.Reason)}}</dd>
              <dt>Decided by</dt><dd>{{E(a.DecidedBy)}}</dd>
              <dt>Decided at</dt><dd>{{(a.DecidedAt is null ? "" : At(a.DecidedAt.Value))}}</dd>
              </dl>
              </section>
              """;

        var scoreHtml = a.Score is null
            ? "<p class=\"muted\">No score: the decision engine did not answer when this application was submitted.</p>"
            : $"<dl><dt>Score</dt><dd>{a.Score} / 100</dd><dt>Recommendation</dt><dd>{Recommendation(a.Recommendation)}</dd></dl>";

        return Layout($"Application from {a.Applicant.Name}", $$"""
            <p><a href="/staff?status={{E(a.Status)}}">&larr; Back to the queue</a></p>
            <h1>{{E(a.Applicant.Name)}} {{StatusBadge(a.Status)}}</h1>
            {{bannerHtml}}
            <div class="grid">
            <section aria-labelledby="h-app">
            <h2 id="h-app">Application</h2>
            <dl>
            <dt>Applicant</dt><dd>{{E(a.Applicant.Name)}}</dd>
            <dt>Email</dt><dd>{{E(a.Applicant.Email)}}</dd>
            <dt>Amount</dt><dd>{{Dollars(a.Amount)}}</dd>
            <dt>Term</dt><dd>{{a.TermMonths}} months</dd>
            <dt>Purpose</dt><dd>{{E(a.Purpose)}}</dd>
            <dt>Submitted</dt><dd>{{At(a.SubmittedAt)}}</dd>
            <dt>Application id</dt><dd class="mono">{{a.Id}}</dd>
            </dl>
            </section>
            <section aria-labelledby="h-score">
            <h2 id="h-score">Scoring</h2>
            {{scoreHtml}}
            </section>
            </div>
            {{decisionHtml}}
            {{AuditTrail(trail)}}
            """);
    }

    private static string DecisionForm(Application a, FormState? form)
    {
        var errors = form?.Errors ?? new Dictionary<string, string>();
        string Err(string field) => errors.TryGetValue(field, out var m)
            ? $"<p class=\"field-error\" id=\"{field}-error\">{E(m)}</p>" : "";
        string Invalid(string field) => errors.ContainsKey(field) ? " aria-invalid=\"true\"" : "";
        string Describe(string field) => $"{field}-hint" + (errors.ContainsKey(field) ? $" {field}-error" : "");

        var summary = "";
        if (errors.Count > 0)
        {
            var links = new StringBuilder();
            foreach (var (field, message) in errors)
                links.Append($"<li><a href=\"#{(field == "decision" ? "decision-buttons" : field)}\">{E(message)}</a></li>");
            summary = $"<div class=\"notice error\" role=\"alert\"><p><strong>The decision was not sent.</strong> Fix this and try again:</p><ul>{links}</ul></div>";
        }

        return $$"""
            <section aria-labelledby="h-form">
            <h2 id="h-form">Decide</h2>
            {{summary}}
            <form method="post" action="/staff/applications/{{a.Id}}/decision" class="decision">
            <div class="field">
            <label for="reviewer">Reviewer name</label>
            <p class="hint" id="reviewer-hint">Free text, at most {{Validation.MaxReviewer}} characters. Recorded in the audit trail.</p>
            {{Err("reviewer")}}
            <input type="text" id="reviewer" name="reviewer" maxlength="{{Validation.MaxReviewer}}" required autocomplete="off"
              aria-describedby="{{Describe("reviewer")}}"{{Invalid("reviewer")}} value="{{E(form?.Reviewer)}}">
            </div>
            <div class="field">
            <label for="reason">Reason</label>
            <p class="hint" id="reason-hint">Required, at most {{Validation.MaxReason}} characters. Recorded in the audit trail and shown to the next reader.</p>
            {{Err("reason")}}
            <textarea id="reason" name="reason" rows="4" maxlength="{{Validation.MaxReason}}" required
              aria-describedby="{{Describe("reason")}}"{{Invalid("reason")}}>{{E(form?.Reason)}}</textarea>
            </div>
            {{Err("decision")}}
            <div class="buttons" id="decision-buttons" tabindex="-1">
            <button type="submit" name="decision" value="approved" class="btn btn-approve">Approve</button>
            <button type="submit" name="decision" value="rejected" class="btn btn-reject">Reject</button>
            </div>
            <p class="hint">A decision cannot be changed afterwards.</p>
            </form>
            </section>
            """;
    }

    private static string AuditTrail(IReadOnlyList<AuditEvent>? trail)
    {
        string inner;
        if (trail is null)
            inner = "<p class=\"muted\">The audit trail cannot be read right now (the audit service did not answer). Reload the page to try again.</p>";
        else if (trail.Count == 0)
            inner = "<p class=\"muted\">No audit events are recorded for this application.</p>";
        else
        {
            var rows = new StringBuilder();
            foreach (var e in trail)
                rows.Append($"<tr><td data-label=\"When\">{At(e.At)}</td><td data-label=\"Who\">{E(e.Who)}</td><td data-label=\"Action\">{E(e.Action)}</td><td data-label=\"Reason\" class=\"wrap-text\">{(string.IsNullOrEmpty(e.Reason) ? "<span class=\"muted\">none</span>" : E(e.Reason))}</td></tr>");
            inner = $"<table class=\"queue\"><caption class=\"sr-only\">Audit events, in the order they were stored</caption><thead><tr><th scope=\"col\">When</th><th scope=\"col\">Who</th><th scope=\"col\">Action</th><th scope=\"col\">Reason</th></tr></thead><tbody>{rows}</tbody></table>";
        }
        return $"<section aria-labelledby=\"h-audit\"><h2 id=\"h-audit\">Audit trail</h2>{inner}</section>";
    }

    // The stylesheet is compiled into the assembly (see Api.csproj), so the container needs no extra files
    // and the service never reads or writes the disk while it runs.
    private static class Css
    {
        public static readonly Lazy<string> Value = new(() =>
        {
            using var stream = typeof(StaffUi).Assembly.GetManifestResourceStream("staff.css")
                ?? throw new InvalidOperationException("staff.css is not embedded");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        });
    }
}
