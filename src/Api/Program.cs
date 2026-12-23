using System.Diagnostics;
using LoanReview.Api;

var builder = WebApplication.CreateBuilder(args);

// ---- Logging: one JSON object per line on stdout ----
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o =>
{
    o.IncludeScopes = true; // the scope carries the request id
    o.UseUtcTimestamp = true;
    o.TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
});
// ASP.NET logs two lines per request by itself; our own request log (below) replaces them.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);

// Requests here are small JSON documents; refuse anything over 64 KB.
builder.WebHost.ConfigureKestrel(o =>
{
    o.AddServerHeader = false;
    o.Limits.MaxRequestBodySize = 64 * 1024;
});

// ---- Services ----
builder.Services.AddSingleton<Metrics>();
builder.Services.AddHttpContextAccessor();

// Where applications are kept: PostgreSQL when DATABASE_HOST is set, otherwise in memory (a laptop, or the
// first rebuild before the database exists). Which one is used is never decided by a failure: if the database
// is set but not reachable, the pod stays not ready and keeps trying; it does not fall back to memory.
if (string.IsNullOrWhiteSpace(builder.Configuration["DATABASE_HOST"]))
{
    builder.Services.AddSingleton<IApplicationStore, MemoryApplicationStore>();
}
else
{
    var database = DatabaseSettings.FromConfiguration(builder.Configuration);
    builder.Services.AddSingleton(_ => database.CreateDataSource());
    builder.Services.AddSingleton<IApplicationStore, PostgresApplicationStore>();
}
builder.Services.AddHostedService<TablesInitializer>(); // does nothing for the in-memory store

// URLs of the two services this API calls. In the cluster the deployment sets them (the values in the loan-review-deploy repository).
// Empty means "use the built-in stand-in", so the API also runs alone on a laptop.
var decisionEngineUrl = builder.Configuration["DECISION_ENGINE_URL"];
var auditUrl = builder.Configuration["AUDIT_URL"];

if (string.IsNullOrWhiteSpace(decisionEngineUrl))
    builder.Services.AddSingleton<IScorer, StubScorer>();
else
    builder.Services.AddSingleton<IScorer>(sp => new HttpScorer(NewClient(sp, "decision-engine", decisionEngineUrl)));

if (string.IsNullOrWhiteSpace(auditUrl))
    builder.Services.AddSingleton<IAuditSink, StubAuditSink>();
else
    builder.Services.AddSingleton<IAuditSink>(sp => new HttpAuditSink(NewClient(sp, "audit", auditUrl)));

var app = builder.Build();

// ---- Every request: request id, access log, metrics, last-resort error handling ----
var requestLog = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("request");
var metrics = app.Services.GetRequiredService<Metrics>();

app.Use(async (context, next) =>
{
    // Keep the caller's request id if it is safe, so one id follows a request across services.
    var requestId = context.Request.Headers["X-Request-Id"].FirstOrDefault();
    if (!Validation.IsSafeRequestId(requestId)) requestId = Guid.NewGuid().ToString("N");
    context.Items["RequestId"] = requestId;
    context.Response.Headers["X-Request-Id"] = requestId;

    var timer = Stopwatch.StartNew();
    using (requestLog.BeginScope("{RequestId}", requestId))
    {
        try
        {
            await next();
        }
        catch (BadHttpRequestException e) // unreadable JSON, body too large
        {
            context.Response.StatusCode = e.StatusCode;
            await context.Response.WriteAsJsonAsync(new ErrorResponse("bad request"));
        }
        catch (Exception e)
        {
            requestLog.LogError(e, "unhandled error");
            context.Response.StatusCode = 500;
            await context.Response.WriteAsJsonAsync(new ErrorResponse("internal error"));
        }

        // The route pattern, not the real path: it keeps metrics small and the log free of ids in the URL.
        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
        var method = HttpMethods.IsGet(context.Request.Method) ? "GET" : HttpMethods.IsPost(context.Request.Method) ? "POST" : "OTHER";
        metrics.ObserveRequest(method, route, context.Response.StatusCode, timer.Elapsed.TotalSeconds);

        // Probes run every few seconds; they are logged at Debug so they do not drown the real traffic.
        var probe = route is "/healthz" or "/readyz" or "/metrics";
        requestLog.Log(probe ? LogLevel.Debug : LogLevel.Information,
            "{Method} {Route} {Status} {DurationMs}ms",
            method, route, context.Response.StatusCode, (long)timer.Elapsed.TotalMilliseconds);
    }
});

// ---- Paths that are not for people: refused when the request came through the load balancer ----
// The ingress already answers /internal and /metrics with 404, but its path match is case sensitive and our
// routing is not, so /Internal/... would get through it. The load balancer always adds X-Forwarded-For;
// loan-portal and Prometheus call the pods directly and do not send it.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var notForPeople = path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/metrics", StringComparison.OrdinalIgnoreCase);
    if (notForPeople && context.Request.Headers.ContainsKey("X-Forwarded-For"))
    {
        context.Response.StatusCode = 404;
        await context.Response.WriteAsJsonAsync(new ErrorResponse("not found"));
        return;
    }
    await next();
});

Endpoints.Map(app);
app.Run();

// A client for one downstream service. One per service, shared for the life of the process.
static DownstreamClient NewClient(IServiceProvider sp, string target, string url)
{
    var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) }) // re-resolve DNS now and then
    {
        BaseAddress = new Uri(url),
        Timeout = TimeSpan.FromSeconds(2), // per try; short, so a slow service cannot hold our requests for long
    };
    return new DownstreamClient(target, http, sp.GetRequiredService<Metrics>(),
        sp.GetRequiredService<ILoggerFactory>().CreateLogger("downstream"),
        sp.GetRequiredService<IHttpContextAccessor>());
}

// Lets the tests start the app in memory.
public partial class Program { }
