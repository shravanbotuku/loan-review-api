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
    public bool ListFails { get; set; } // reading the trail fails (audit unreachable)
    public List<AuditEvent> Events { get; } = new();
    public Task<bool> RecordAsync(AuditEvent audit, CancellationToken ct)
    {
        if (Succeeds) Events.Add(audit);
        return Task.FromResult(Succeeds);
    }
    public Task<IReadOnlyList<AuditEvent>?> ListAsync(Guid applicationId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<AuditEvent>?>(ListFails ? null : Events.Where(e => e.ApplicationId == applicationId).ToList());
}

// The real app, with the fakes plugged in. Data is in memory unless postgres is true; then the app
// uses the PostgreSQL named by the DATABASE_* environment variables, as it would in the cluster.
public sealed class TestApp : IDisposable
{
    public FakeScorer Scorer { get; } = new();
    public FakeAudit Audit { get; } = new();
    public HttpClient Client { get; }
    private readonly WebApplicationFactory<Program> _factory;

    public TestApp(bool postgres = false)
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<IScorer>(Scorer);
                s.AddSingleton<IAuditSink>(Audit);
                // Even when DATABASE_HOST is set in the environment (CI), the in-memory tests keep using memory.
                if (!postgres) s.AddSingleton<IApplicationStore>(new MemoryApplicationStore());
            }));
        // No automatic redirects: the tests look at the redirect after a decision themselves.
        Client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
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
