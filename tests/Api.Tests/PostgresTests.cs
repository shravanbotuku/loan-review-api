using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon;
using Amazon.Runtime;
using LoanReview.Api;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Api.Tests;

// The PostgreSQL tests run only when a database is configured: DATABASE_HOST, DATABASE_PORT, DATABASE_NAME,
// DATABASE_USER and DATABASE_PASSWORD in the environment (see the README, "Run it locally"). Without them they
// are reported as skipped, so a plain `dotnet test` still passes.
public static class Db
{
    public const string NoDatabase = "no database configured: set DATABASE_HOST and the other DATABASE_ variables (see the README)";

    public static bool Configured => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DATABASE_HOST"));

    public static DatabaseSettings Settings =>
        DatabaseSettings.FromConfiguration(new ConfigurationBuilder().AddEnvironmentVariables().Build());
}

// All the tests that need a database are in this one class: xUnit runs the tests of one class one after the other,
// so each can empty the tables first without disturbing another.
public class PostgresTests
{
    // A store on a new data source (a new pool), with empty tables.
    private static async Task<PostgresApplicationStore> FreshStore()
    {
        var db = Db.Settings.CreateDataSource();
        // The schema "api" is made by the infrastructure in the cluster; here the test makes it.
        await using (var cmd = db.CreateCommand("CREATE SCHEMA IF NOT EXISTS api")) await cmd.ExecuteNonQueryAsync();
        var store = new PostgresApplicationStore(db, NullLogger<PostgresApplicationStore>.Instance);
        await store.EnsureTablesAsync(default);
        await using (var cmd = db.CreateCommand("TRUNCATE api.decisions, api.applications")) await cmd.ExecuteNonQueryAsync();
        return store;
    }

    private static Application NewApplication(DateTimeOffset? submittedAt = null, string name = "Test Person") =>
        new(Guid.NewGuid(), new Applicant(name, "test.person@example.com"), 2_500_000, 36, "car",
            Statuses.Submitted, submittedAt ?? DateTimeOffset.UtcNow, 72, "approve", null, null, null);

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task An_application_can_be_stored_and_read_back()
    {
        var store = await FreshStore();
        var app = NewApplication();
        Assert.True(await store.TryAddAsync(app, default));

        var read = await store.GetAsync(app.Id, default);

        Assert.NotNull(read);
        Assert.Equal(app.Applicant, read.Applicant);
        Assert.Equal(app.Amount, read.Amount);
        Assert.Equal(app.TermMonths, read.TermMonths);
        Assert.Equal(app.Purpose, read.Purpose);
        Assert.Equal(Statuses.Submitted, read.Status);
        Assert.Equal(72, read.Score);
        Assert.Equal("approve", read.Recommendation);
        Assert.Null(read.DecidedAt);
        // PostgreSQL keeps microseconds; .NET keeps finer ticks.
        Assert.True((app.SubmittedAt - read.SubmittedAt).Duration() < TimeSpan.FromMilliseconds(1));
        Assert.Null(await store.GetAsync(Guid.NewGuid(), default));
    }

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task Text_with_sql_in_it_is_stored_as_plain_text()
    {
        var store = await FreshStore();
        var app = NewApplication(name: "Robert'); DROP TABLE api.applications;--");
        await store.TryAddAsync(app, default);

        Assert.Equal(app.Applicant.Name, (await store.GetAsync(app.Id, default))!.Applicant.Name);
        Assert.Single(await store.ListAsync(Statuses.Submitted, default)); // the table is still there
    }

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task The_queue_is_oldest_first_and_split_by_status()
    {
        var store = await FreshStore();
        var now = DateTimeOffset.UtcNow;
        var newest = NewApplication(now);
        var oldest = NewApplication(now.AddMinutes(-10));
        var middle = NewApplication(now.AddMinutes(-5));
        foreach (var a in new[] { newest, oldest, middle }) await store.TryAddAsync(a, default);
        await store.TryDecideAsync(middle.Id, Statuses.Rejected, "too high", "reviewer-1", now, () => Task.FromResult(true), default);

        var waiting = await store.ListAsync(Statuses.Submitted, default);
        var rejected = await store.ListAsync(Statuses.Rejected, default);

        Assert.Equal(new[] { oldest.Id, newest.Id }, waiting.Select(a => a.Id));
        Assert.Equal(new[] { middle.Id }, rejected.Select(a => a.Id));
        Assert.Equal("too high", rejected[0].Reason);
        Assert.Equal("reviewer-1", rejected[0].DecidedBy);
        Assert.Empty(await store.ListAsync(Statuses.Approved, default));
    }
    private static Task<bool> AuditRecords() => Task.FromResult(true);

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task An_application_can_only_be_decided_once()
    {
        var store = await FreshStore();
        var app = NewApplication();
        await store.TryAddAsync(app, default);

        var first = await store.TryDecideAsync(app.Id, Statuses.Approved, "ok", "reviewer-1", DateTimeOffset.UtcNow, AuditRecords, default);
        var second = await store.TryDecideAsync(app.Id, Statuses.Rejected, "changed my mind", "reviewer-2", DateTimeOffset.UtcNow, AuditRecords, default);
        var unknown = await store.TryDecideAsync(Guid.NewGuid(), Statuses.Approved, "ok", "reviewer-1", DateTimeOffset.UtcNow, AuditRecords, default);

        Assert.Equal(DecideResult.Done, first);
        Assert.Equal(DecideResult.AlreadyDecided, second);
        Assert.Equal(DecideResult.NotFound, unknown);
        var stored = (await store.GetAsync(app.Id, default))!;
        Assert.Equal(Statuses.Approved, stored.Status);
        Assert.Equal("reviewer-1", stored.DecidedBy);
        Assert.NotNull(stored.DecidedAt);
    }

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task Of_many_reviewers_at_once_exactly_one_decision_is_saved_and_audited()
    {
        var store = await FreshStore();
        var app = NewApplication();
        await store.TryAddAsync(app, default);
        var audited = 0;

        // Audit takes a moment, so the other reviewers really do wait for the first one.
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            store.TryDecideAsync(app.Id, i % 2 == 0 ? Statuses.Approved : Statuses.Rejected, "reason", $"reviewer-{i}", DateTimeOffset.UtcNow,
                async () => { Interlocked.Increment(ref audited); await Task.Delay(200); return true; }, default)));

        Assert.Equal(1, results.Count(r => r == DecideResult.Done));
        Assert.Equal(9, results.Count(r => r == DecideResult.AlreadyDecided));
        Assert.Equal(1, audited); // audit was asked about the one decision that stands, and only that one
        Assert.Equal(1L, await CountDecisions(store));
    }

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task When_audit_refuses_no_decision_is_left()
    {
        var store = await FreshStore();
        var app = NewApplication();
        await store.TryAddAsync(app, default);

        var refused = await store.TryDecideAsync(app.Id, Statuses.Approved, "ok", "reviewer-1", DateTimeOffset.UtcNow, () => Task.FromResult(false), default);

        Assert.Equal(DecideResult.NotRecorded, refused);
        var stored = (await store.GetAsync(app.Id, default))!;
        Assert.Equal(Statuses.Submitted, stored.Status);
        Assert.Null(stored.DecidedBy);
        Assert.Equal(0L, await CountDecisions(store));
        // and it can be decided again
        Assert.Equal(DecideResult.Done, await store.TryDecideAsync(app.Id, Statuses.Rejected, "no", "reviewer-2", DateTimeOffset.UtcNow, AuditRecords, default));
    }

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task When_the_audit_call_fails_with_an_error_no_decision_is_left()
    {
        var store = await FreshStore();
        var app = NewApplication();
        await store.TryAddAsync(app, default);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.TryDecideAsync(app.Id, Statuses.Approved, "ok", "reviewer-1", DateTimeOffset.UtcNow, () => throw new InvalidOperationException("audit broke"), default));

        Assert.Equal(0L, await CountDecisions(store));
    }

    // The pod dying (or the connection being lost) after the insert and before the commit. The test cuts the
    // connection from the server side while the decision is waiting for audit.
    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task Work_abandoned_between_the_insert_and_the_commit_leaves_no_decision()
    {
        var store = await FreshStore();
        var app = NewApplication();
        await store.TryAddAsync(app, default);
        var insideAudit = new TaskCompletionSource();
        var finishAudit = new TaskCompletionSource();

        var deciding = store.TryDecideAsync(app.Id, Statuses.Approved, "ok", "reviewer-1", DateTimeOffset.UtcNow,
            async () => { insideAudit.SetResult(); await finishAudit.Task; return true; }, default);
        await insideAudit.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // While audit is being called nobody else can see the decision.
        Assert.Equal(Statuses.Submitted, (await store.GetAsync(app.Id, default))!.Status);

        // Cut the connection that holds the open transaction.
        await using (var kill = Db.Settings.CreateDataSource().CreateCommand(
            "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = 'loan-review-api' AND state = 'idle in transaction'"))
            Assert.Equal(1, await CountRows(kill));
        finishAudit.SetResult(); // audit "answers" after the connection is gone: the commit cannot happen

        await Assert.ThrowsAnyAsync<Exception>(() => deciding);
        Assert.Equal(0L, await CountDecisions(store));
        Assert.Equal(Statuses.Submitted, (await store.GetAsync(app.Id, default))!.Status);
    }

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task A_second_reviewer_waits_for_the_first_and_succeeds_if_the_first_is_rolled_back()
    {
        var store = await FreshStore();
        var app = NewApplication();
        await store.TryAddAsync(app, default);
        var insideAudit = new TaskCompletionSource();
        var finishAudit = new TaskCompletionSource<bool>();

        var first = store.TryDecideAsync(app.Id, Statuses.Approved, "ok", "reviewer-1", DateTimeOffset.UtcNow,
            async () => { insideAudit.SetResult(); return await finishAudit.Task; }, default);
        await insideAudit.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = store.TryDecideAsync(app.Id, Statuses.Rejected, "no", "reviewer-2", DateTimeOffset.UtcNow, AuditRecords, default);

        await Task.Delay(500);
        Assert.False(second.IsCompleted); // it is waiting for the first
        finishAudit.SetResult(false);     // audit refused the first decision

        Assert.Equal(DecideResult.NotRecorded, await first);
        Assert.Equal(DecideResult.Done, await second);
        Assert.Equal("reviewer-2", (await store.GetAsync(app.Id, default))!.DecidedBy);
    }

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task A_second_reviewer_gets_busy_if_the_first_takes_longer_than_the_command_timeout()
    {
        var store = await FreshStore();
        var app = NewApplication();
        await store.TryAddAsync(app, default);
        var insideAudit = new TaskCompletionSource();
        var finishAudit = new TaskCompletionSource<bool>();

        var first = store.TryDecideAsync(app.Id, Statuses.Approved, "ok", "reviewer-1", DateTimeOffset.UtcNow,
            async () => { insideAudit.SetResult(); return await finishAudit.Task; }, default);
        await insideAudit.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Waits the 10 seconds of the command timeout, then gives up with a clear answer.
        Assert.Equal(DecideResult.Busy, await store.TryDecideAsync(app.Id, Statuses.Rejected, "no", "reviewer-2", DateTimeOffset.UtcNow, AuditRecords, default));

        finishAudit.SetResult(true);
        Assert.Equal(DecideResult.Done, await first);
    }

    private static async Task<long> CountDecisions(PostgresApplicationStore store)
    {
        await using var cmd = Db.Settings.CreateDataSource().CreateCommand("SELECT count(*) FROM api.decisions");
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<int> CountRows(NpgsqlCommand cmd)
    {
        var rows = 0;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows++;
        return rows;
    }

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task Several_pods_can_create_the_tables_at_the_same_moment()
    {
        await FreshStore(); // makes sure the schema exists
        // Start from nothing, like a first deployment.
        await using (var admin = Db.Settings.CreateDataSource())
        await using (var drop = admin.CreateCommand("DROP TABLE IF EXISTS api.decisions, api.applications"))
            await drop.ExecuteNonQueryAsync();

        // Eight "pods", each with its own connection pool, all start together.
        var pods = Enumerable.Range(0, 8)
            .Select(_ => new PostgresApplicationStore(Db.Settings.CreateDataSource(), NullLogger<PostgresApplicationStore>.Instance))
            .ToList();
        await Task.WhenAll(pods.Select(p => p.EnsureTablesAsync(default)));

        Assert.All(pods, p => Assert.True(p.IsReadyAsync(default).Result));
        // and running it again changes nothing
        await pods[0].EnsureTablesAsync(default);
    }

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task The_store_is_not_ready_until_the_tables_exist()
    {
        var store = new PostgresApplicationStore(Db.Settings.CreateDataSource(), NullLogger<PostgresApplicationStore>.Instance);
        Assert.False(await store.IsReadyAsync(default));

        await FreshStore(); // schema exists
        await store.EnsureTablesAsync(default);
        Assert.True(await store.IsReadyAsync(default));
    }

    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task The_store_is_not_ready_when_the_database_cannot_be_reached()
    {
        await FreshStore();
        // Same settings, but nothing listens on port 1.
        var unreachable = (Db.Settings with { Port = 1 }).CreateDataSource();
        var store = new PostgresApplicationStore(unreachable, NullLogger<PostgresApplicationStore>.Instance);

        Assert.False(await store.IsReadyAsync(default));
        await Assert.ThrowsAnyAsync<Exception>(() => store.EnsureTablesAsync(default)); // the start-up loop would retry
    }

    // The whole service on PostgreSQL: submit, wait in the queue, decide, read the status.
    [Fact(Skip = Db.NoDatabase, SkipUnless = nameof(Db.Configured), SkipType = typeof(Db))]
    public async Task The_service_works_end_to_end_on_postgresql()
    {
        await FreshStore();
        using var app = new TestApp(postgres: true);

        // Ready only once the start-up has created the tables.
        HttpStatusCode ready = default;
        for (var i = 0; i < 50 && ready != HttpStatusCode.OK; i++)
        {
            ready = (await app.Client.GetAsync("/readyz")).StatusCode;
            if (ready != HttpStatusCode.OK) await Task.Delay(200);
        }
        Assert.Equal(HttpStatusCode.OK, ready);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/healthz")).StatusCode);

        var submit = await app.Client.PostAsJsonAsync("/internal/v1/applications", TestApp.ValidApplication);
        Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);
        var id = (await submit.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("applicationId").GetGuid();

        var queue = await app.Client.GetFromJsonAsync<JsonElement>("/v1/applications");
        Assert.Equal(id, queue.GetProperty("items")[0].GetProperty("id").GetGuid());

        var decide = await app.Client.PostAsJsonAsync($"/v1/applications/{id}/decision",
            new { decision = "approved", reason = "income verified", reviewer = "reviewer-1" });
        Assert.Equal(HttpStatusCode.OK, decide.StatusCode);

        var status = await app.Client.GetFromJsonAsync<JsonElement>($"/internal/v1/applications/{id}/status");
        Assert.Equal("approved", status.GetProperty("status").GetString());
        Assert.Equal("income verified", status.GetProperty("reason").GetString());

        // If audit cannot record a decision, the decision is undone in the database too.
        var second = await app.Client.PostAsJsonAsync("/internal/v1/applications", TestApp.ValidApplication);
        var secondId = (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("applicationId").GetGuid();
        app.Audit.Succeeds = false;
        var refused = await app.Client.PostAsJsonAsync($"/v1/applications/{secondId}/decision",
            new { decision = "rejected", reason = "no", reviewer = "reviewer-1" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        var after = await app.Client.GetFromJsonAsync<JsonElement>($"/internal/v1/applications/{secondId}/status");
        Assert.Equal("submitted", after.GetProperty("status").GetString());
    }
}

// These need no database: how the settings are read and checked, and what an IAM token looks like.
public class DatabaseSettingsTests
{
    private static DatabaseSettings Read(Dictionary<string, string?> values) =>
        DatabaseSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(values).Build());

    private static Dictionary<string, string?> Cluster() => new()
    {
        ["DATABASE_HOST"] = "db.example.internal",
        ["DATABASE_PORT"] = "5432",
        ["DATABASE_NAME"] = "loan_review",
        ["DATABASE_USER"] = "api",
        ["DATABASE_CA_FILE"] = "/certs/rds-bundle.pem",
        ["AWS_REGION"] = "us-east-1",
    };

    [Fact]
    public void In_the_cluster_the_connection_checks_the_certificate_and_the_host_name()
    {
        var cs = Read(Cluster()).ConnectionString();

        Assert.Equal(SslMode.VerifyFull, cs.SslMode); // VerifyFull = certificate chain AND host name
        Assert.Equal("/certs/rds-bundle.pem", cs.RootCertificate);
        Assert.Equal("api", cs.Username);
        Assert.Null(cs.Password); // the password is an IAM token, added by the password provider
        Assert.Equal(5, cs.MaxPoolSize);
    }

    [Fact]
    public void A_local_run_with_a_password_and_no_certificate_does_not_use_tls()
    {
        var values = Cluster();
        values.Remove("DATABASE_CA_FILE");
        values.Remove("AWS_REGION");
        values["DATABASE_PASSWORD"] = "local-only";

        var settings = Read(values);

        Assert.Equal(SslMode.Disable, settings.ConnectionString().SslMode);
        Assert.Equal("local-only", settings.Password);
    }

    [Theory]
    [InlineData("DATABASE_CA_FILE")]
    [InlineData("AWS_REGION")]
    [InlineData("DATABASE_NAME")]
    [InlineData("DATABASE_USER")]
    public void A_missing_setting_stops_the_start(string missing)
    {
        var values = Cluster();
        values.Remove(missing);

        Assert.Throws<InvalidOperationException>(() => Read(values));
    }

    [Fact]
    public async Task The_sign_in_token_is_made_for_this_host_port_and_user_and_lasts_15_minutes()
    {
        // Made-up credentials: the token is only signed here, nothing is sent to AWS.
        var credentials = new BasicAWSCredentials("test-access-key", "test-secret-key");
        var provider = new RdsTokenProvider(RegionEndpoint.USEast1, "db.example.internal", 5432, "api", credentials);

        var token = await provider.GetTokenAsync(default);

        Assert.StartsWith("db.example.internal:5432/", token);
        Assert.Contains("Action=connect", token);
        Assert.Contains("DBUser=api", token);
        Assert.Contains("X-Amz-Expires=900", token);
        Assert.Contains("us-east-1", token);
    }
}
