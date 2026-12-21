using System.Net;
using LoanReview.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Api.Tests;

public class StoreTests
{
    [Fact]
    public void An_application_can_only_be_decided_once()
    {
        var store = new ApplicationStore();
        var app = new Application(Guid.NewGuid(), new Applicant("A", "a@example.com"), 100, 12, "car",
            Statuses.Submitted, DateTimeOffset.UtcNow, null, null, null, null, null);
        store.TryAdd(app);

        var first = store.TryDecide(app.Id, Statuses.Approved, "ok", "reviewer-1", DateTimeOffset.UtcNow, out _);
        var second = store.TryDecide(app.Id, Statuses.Rejected, "changed my mind", "reviewer-2", DateTimeOffset.UtcNow, out _);

        Assert.Equal(ApplicationStore.DecideResult.Done, first);
        Assert.Equal(ApplicationStore.DecideResult.AlreadyDecided, second);
        Assert.Equal(Statuses.Approved, store.Get(app.Id)!.Status);
    }
}

public class RetryTests
{
    // A fake network: answers with the given status codes in order and counts the calls.
    private sealed class ScriptedHandler(params HttpStatusCode[] answers) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var status = answers[Math.Min(Calls, answers.Length - 1)];
            Calls++;
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }

    private static DownstreamClient Client(ScriptedHandler handler) =>
        new("test", new HttpClient(handler) { BaseAddress = new Uri("http://example.test") },
            new Metrics(), NullLogger.Instance, new HttpContextAccessor())
        { RetryDelay = TimeSpan.Zero };

    [Fact]
    public async Task A_server_error_is_retried_until_it_works()
    {
        var handler = new ScriptedHandler(HttpStatusCode.ServiceUnavailable, HttpStatusCode.BadGateway, HttpStatusCode.OK);
        using var response = await Client(handler).PostJsonAsync("/x", new { }, idempotent: true, CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, response!.StatusCode);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task A_client_error_is_not_retried()
    {
        var handler = new ScriptedHandler(HttpStatusCode.BadRequest);
        using var response = await Client(handler).PostJsonAsync("/x", new { }, idempotent: true, CancellationToken.None);

        Assert.Equal(HttpStatusCode.BadRequest, response!.StatusCode);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task A_call_that_is_not_safe_to_repeat_is_tried_once()
    {
        var handler = new ScriptedHandler(HttpStatusCode.ServiceUnavailable);
        using var response = await Client(handler).PostJsonAsync("/x", new { }, idempotent: false, CancellationToken.None);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response!.StatusCode);
        Assert.Equal(1, handler.Calls);
    }
}
