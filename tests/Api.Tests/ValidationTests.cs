using LoanReview.Api;

namespace Api.Tests;

public class ValidationTests
{
    private static SubmitRequest Valid() =>
        new(new Applicant("Test Person", "test.person@example.com"), 2_500_000, 36, "home improvement");

    [Fact]
    public void A_complete_application_is_accepted() =>
        Assert.Null(Validation.CheckSubmit(Valid()));

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(1_000_000_001)]
    public void An_amount_outside_the_range_is_rejected(long amount) =>
        Assert.NotNull(Validation.CheckSubmit(Valid() with { Amount = amount }));

    [Fact]
    public void A_missing_applicant_or_a_bad_email_is_rejected()
    {
        Assert.NotNull(Validation.CheckSubmit(Valid() with { Applicant = null }));
        Assert.NotNull(Validation.CheckSubmit(Valid() with { Applicant = new Applicant("Test Person", "not-an-email") }));
    }

    [Fact]
    public void A_decision_needs_approved_or_rejected_and_a_reason()
    {
        Assert.Null(Validation.CheckDecision(new DecisionRequest("approved", "income verified", "reviewer-1")));
        Assert.NotNull(Validation.CheckDecision(new DecisionRequest("maybe", "x", "reviewer-1")));
        Assert.NotNull(Validation.CheckDecision(new DecisionRequest("rejected", "  ", "reviewer-1")));
    }
}
