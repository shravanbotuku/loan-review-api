using System.Text.RegularExpressions;

namespace LoanReview.Api;

// Input checks. Each method returns an error text, or null when the input is fine.
public static class Validation
{
    // Limits keep one request from storing something huge in memory.
    private const int MaxText = 200;
    private const long MaxAmountCents = 1_000_000_000; // 10 million in the currency's main unit
    // Also used by the staff pages for the form limits, so the form and the check cannot drift apart.
    public const int MaxReason = 500;
    public const int MaxReviewer = 64;

    public static string? CheckSubmit(SubmitRequest? r)
    {
        if (r is null) return "body is required";
        if (r.Applicant is null) return "applicant is required";
        if (string.IsNullOrWhiteSpace(r.Applicant.Name) || r.Applicant.Name.Length > MaxText)
            return "applicant.name is required (at most 200 characters)";
        // A deliberately simple email check: something@something. Real checking is the mail server's job.
        if (string.IsNullOrWhiteSpace(r.Applicant.Email) || r.Applicant.Email.Length > MaxText
            || !Regex.IsMatch(r.Applicant.Email, @"^[^@\s]+@[^@\s]+$"))
            return "applicant.email must look like name@example.com";
        if (r.Amount is null or <= 0 or > MaxAmountCents)
            return "amount is required, in cents, between 1 and 1000000000";
        if (r.TermMonths is null or < 1 or > 360)
            return "termMonths is required, between 1 and 360";
        if (string.IsNullOrWhiteSpace(r.Purpose) || r.Purpose.Trim().Length > 64)
            return "purpose is required (at most 64 characters)";
        return null;
    }

    public static string? CheckDecision(DecisionRequest? r)
    {
        if (r is null) return "body is required";
        if (r.Decision is not (Statuses.Approved or Statuses.Rejected))
            return "decision must be \"approved\" or \"rejected\"";
        if (string.IsNullOrWhiteSpace(r.Reason) || r.Reason.Length > MaxReason)
            return "reason is required (at most 500 characters)";
        if (string.IsNullOrWhiteSpace(r.Reviewer) || r.Reviewer.Length > MaxReviewer)
            return "reviewer is required (at most 64 characters)";
        return null;
    }

    // A request id from a caller is only trusted if it is short and made of safe characters,
    // because it goes into our logs and into the calls we make.
    public static bool IsSafeRequestId(string? id) =>
        id is not null && Regex.IsMatch(id, @"^[A-Za-z0-9._-]{1,64}$");
}
