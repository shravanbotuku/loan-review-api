using LoanReview.Api;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Api.Tests;

// Stand-ins for decision-engine and audit that the tests control.
public sealed class FakeScorer : IScorer
{
    public ScoreResult? Answer { get; set; } = new("x", 72, "approve", "fake");
    public Task<ScoreResult?> ScoreAsync(ScoreRequest request, CancellationToken ct) => Task.FromResult(Answer);
}

public sealed class FakeAudit : IAuditSink
{
    public bool Succeeds { get; set; } = true;
    public List<AuditEvent> Events { get; } = new();
    public Task<bool> RecordAsync(AuditEvent audit, CancellationToken ct)
    {
        if (Succeeds) Events.Add(audit);
        return Task.FromResult(Succeeds);
    }
}

// The real app, started in memory, with the fakes plugged in.
public sealed class TestApp : IDisposable
{
    public FakeScorer Scorer { get; } = new();
    public FakeAudit Audit { get; } = new();
    public HttpClient Client { get; }
    private readonly WebApplicationFactory<Program> _factory;

    public TestApp()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IScorer>(Scorer);
                s.AddSingleton<IAuditSink>(Audit);
            }));
        Client = _factory.CreateClient();
    }

    public void Dispose()
    {
        Client.Dispose();
        _factory.Dispose();
    }

    // A valid submit body (synthetic data).
    public static object ValidApplication => new
    {
        applicant = new { name = "Test Person", email = "test.person@example.com" },
        amount = 2_500_000,
        termMonths = 36,
        purpose = "home improvement",
    };
}
