using Npgsql;

namespace LoanReview.Api;

// Applications and decisions in PostgreSQL, in the schema "api" (the schema is named after the service, and the
// database user "api" owns it; infrastructure creates both). The service creates its own tables in it.
// Every value goes in as a parameter. Nothing built from user text is ever part of the SQL.
public sealed class PostgresApplicationStore(NpgsqlDataSource db, ILogger<PostgresApplicationStore> log) : IApplicationStore
{
    // An application is one row in applications; its decision is one row in decisions (at most one per application,
    // enforced by the primary key). "Not decided" simply means no row in decisions.
    private const string CreateTablesSql = """
        SELECT pg_advisory_xact_lock(7300001);

        CREATE TABLE IF NOT EXISTS api.applications (
            id               uuid PRIMARY KEY,
            applicant_name   text NOT NULL,
            applicant_email  text NOT NULL,
            amount           bigint NOT NULL,
            term_months      integer NOT NULL,
            purpose          text NOT NULL,
            submitted_at     timestamptz NOT NULL,
            score            integer,
            recommendation   text
        );

        CREATE TABLE IF NOT EXISTS api.decisions (
            application_id   uuid PRIMARY KEY REFERENCES api.applications (id),
            decision         text NOT NULL CHECK (decision IN ('approved', 'rejected')),
            reason           text NOT NULL,
            decided_by       text NOT NULL,
            decided_at       timestamptz NOT NULL
        );

        CREATE INDEX IF NOT EXISTS applications_submitted_at ON api.applications (submitted_at);
        """;

    // One application with its decision (if any), in the shape of the Application record.
    private const string SelectSql = """
        SELECT a.id, a.applicant_name, a.applicant_email, a.amount, a.term_months, a.purpose,
               COALESCE(d.decision, 'submitted'), a.submitted_at, a.score, a.recommendation,
               d.decided_at, d.reason, d.decided_by
        FROM api.applications a
        LEFT JOIN api.decisions d ON d.application_id = a.id
        """;

    private volatile bool _tablesReady;

    // Creates the tables. Safe to run in several pods at the same moment: the advisory lock (held until the transaction
    // ends) makes the pods go one after the other, and IF NOT EXISTS makes every run after the first do nothing.
    public async Task EnsureTablesAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await using (var cmd = new NpgsqlCommand(CreateTablesSql, conn, tx))
            await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        _tablesReady = true;
    }

    // Not ready until the tables exist, and then only while the database answers.
    public async Task<bool> IsReadyAsync(CancellationToken ct)
    {
        if (!_tablesReady) return false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(2)); // a probe must answer quickly
            await using var cmd = db.CreateCommand("SELECT 1");
            await cmd.ExecuteScalarAsync(limit.Token);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning("database check failed: {Error}", e.Message);
            return false;
        }
    }

    public async Task<bool> TryAddAsync(Application app, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand("""
            INSERT INTO api.applications (id, applicant_name, applicant_email, amount, term_months, purpose, submitted_at, score, recommendation)
            VALUES (@id, @name, @email, @amount, @term, @purpose, @submitted, @score, @recommendation)
            """);
        cmd.Parameters.AddWithValue("id", app.Id);
        cmd.Parameters.AddWithValue("name", app.Applicant.Name!);
        cmd.Parameters.AddWithValue("email", app.Applicant.Email!);
        cmd.Parameters.AddWithValue("amount", app.Amount);
        cmd.Parameters.AddWithValue("term", app.TermMonths);
        cmd.Parameters.AddWithValue("purpose", app.Purpose);
        cmd.Parameters.AddWithValue("submitted", app.SubmittedAt.ToUniversalTime());
        cmd.Parameters.AddWithValue("score", (object?)app.Score ?? DBNull.Value);
        cmd.Parameters.AddWithValue("recommendation", (object?)app.Recommendation ?? DBNull.Value);
        await cmd.ExecuteNonQueryAsync(ct);
        return true; // there is no size limit here, unlike the in-memory store
    }

    public async Task<Application?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(SelectSql + " WHERE a.id = @id");
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? Read(reader) : null;
    }

    public async Task<List<Application>> ListAsync(string status, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand(SelectSql + " WHERE COALESCE(d.decision, 'submitted') = @status ORDER BY a.submitted_at, a.id");
        cmd.Parameters.AddWithValue("status", status);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var items = new List<Application>();
        while (await reader.ReadAsync(ct)) items.Add(Read(reader));
        return items;
    }

    // The decision is written inside a transaction that stays open while audit is called, and is committed only if audit
    // recorded it. So no other request can see a decision that audit does not have, and if the pod is killed or the
    // connection is lost meanwhile, PostgreSQL rolls the transaction back by itself: nothing is left behind.
    // The INSERT adds the decision only if the application exists, and the primary key on decisions makes a second decision
    // a conflict. A second reviewer for the same application waits at the INSERT until the first transaction ends: then it
    // gets "already decided" (the first committed) or succeeds (the first rolled back). If it waits longer than the command
    // timeout (10 seconds) it gets Busy.
    // One case remains: audit recorded the event but the commit then fails. Audit holds an event for a decision that was
    // not saved. That is the safer direction (see "Known limits" in the README).
    public async Task<DecideResult> TryDecideAsync(Guid id, string status, string reason, string reviewer, DateTimeOffset at,
        Func<Task<bool>> record, CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct); // disposed without Commit = rolled back

        int inserted;
        try
        {
            await using var insert = new NpgsqlCommand("""
                INSERT INTO api.decisions (application_id, decision, reason, decided_by, decided_at)
                SELECT @id, @decision, @reason, @by, @at
                WHERE EXISTS (SELECT 1 FROM api.applications WHERE id = @id)
                ON CONFLICT (application_id) DO NOTHING
                """, conn, tx);
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("decision", status);
            insert.Parameters.AddWithValue("reason", reason);
            insert.Parameters.AddWithValue("by", reviewer);
            insert.Parameters.AddWithValue("at", at.ToUniversalTime());
            inserted = await insert.ExecuteNonQueryAsync(ct);
        }
        catch (NpgsqlException e) when (e.InnerException is TimeoutException)
        {
            return DecideResult.Busy;
        }

        if (inserted == 0)
        {
            await using var exists = new NpgsqlCommand("SELECT 1 FROM api.applications WHERE id = @id", conn, tx);
            exists.Parameters.AddWithValue("id", id);
            return await exists.ExecuteScalarAsync(ct) is null ? DecideResult.NotFound : DecideResult.AlreadyDecided;
        }

        // If record throws, the exception leaves this method and the transaction is rolled back.
        if (!await record()) return DecideResult.NotRecorded;

        await tx.CommitAsync(ct);
        return DecideResult.Done;
    }

    // Column order is the one in SelectSql.
    private static Application Read(NpgsqlDataReader r) => new(
        r.GetGuid(0),
        new Applicant(r.GetString(1), r.GetString(2)),
        r.GetInt64(3),
        r.GetInt32(4),
        r.GetString(5),
        r.GetString(6),
        r.GetFieldValue<DateTimeOffset>(7),
        r.IsDBNull(8) ? null : r.GetInt32(8),
        r.IsDBNull(9) ? null : r.GetString(9),
        r.IsDBNull(10) ? null : r.GetFieldValue<DateTimeOffset>(10),
        r.IsDBNull(11) ? null : r.GetString(11),
        r.IsDBNull(12) ? null : r.GetString(12));
}

// Creates the tables at start-up, and keeps trying while the database is not reachable (the pod stays not ready
// meanwhile, and does not crash or fall back to memory).
public sealed class TablesInitializer(IApplicationStore store, ILogger<TablesInitializer> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (store is not PostgresApplicationStore postgres) return; // the in-memory store has nothing to create

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await postgres.EnsureTablesAsync(stoppingToken);
                log.LogInformation("database tables are ready");
                return;
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                // The message of a connection error holds no password or token.
                log.LogWarning("database not ready yet, trying again in 5 seconds: {Error}", e.Message);
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }
}
