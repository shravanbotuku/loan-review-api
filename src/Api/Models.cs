namespace LoanReview.Api;

// What the API sends and receives. Fields that a caller can leave out are nullable on purpose:
// a missing field then shows up as null, and Validation turns that into a clear 400
// instead of silently using 0 or "".

// The applicant, as submitted by loan-portal. Synthetic data only.
public sealed record Applicant(string? Name, string? Email);

// Body of POST /internal/v1/applications.
// Amount is in cents (an integer, never a decimal).
public sealed record SubmitRequest(Applicant? Applicant, long? Amount, int? TermMonths, string? Purpose);

// Body of POST /v1/applications/{id}/decision.
public sealed record DecisionRequest(string? Decision, string? Reason, string? Reviewer);

// Body of the answer to GET /internal/v1/applications/{id}/status. Same shape as the design brief.
public sealed record StatusResponse(Guid ApplicationId, string Status, DateTimeOffset? DecidedAt, string? Reason);

// Every error answer has this shape.
public sealed record ErrorResponse(string Error);

// The three states of an application. Plain strings, because they are the JSON values too.
public static class Statuses
{
    public const string Submitted = "submitted";
    public const string Approved = "approved";
    public const string Rejected = "rejected";

    public static bool IsKnown(string? s) => s is Submitted or Approved or Rejected;
}

// One application as the review queue stores and shows it.
public sealed record Application(
    Guid Id,
    Applicant Applicant,
    long Amount,
    int TermMonths,
    string Purpose,
    string Status,
    DateTimeOffset SubmittedAt,
    int? Score,                 // from decision-engine; null when it was not reachable
    string? Recommendation,     // "approve" | "review" | "decline"; null together with Score
    DateTimeOffset? DecidedAt,
    string? Reason,
    string? DecidedBy);
