using System.Net;
using LoanReview.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace Api.Tests;

public class StoreTests
{
    [Fact]
    public async Task An_application_can_only_be_decided_once()
    {
        var store = new MemoryApplicationStore();
        var app = new Application(Guid.NewGuid(), new Applicant("A", "a@example.com"), 100, 12, "car",
            Statuses.Submitted, DateTimeOffset.UtcNow, null, null, null, null, null);
        await store.TryAddAsync(app, default);

        var first = (await store.TryDecideAsync(app.Id, Statuses.Approved, "ok", "reviewer-1", DateTimeOffset.UtcNow, () => Task.FromResult(true), default));
        var second = (await store.TryDecideAsync(app.Id, Statuses.Rejected, "changed my mind", "reviewer-2", DateTimeOffset.UtcNow, () => Task.FromResult(true), default));

        Assert.Equal(DecideResult.Done, first);
        Assert.Equal(DecideResult.AlreadyDecided, second);
        Assert.Equal(Statuses.Approved, (await store.GetAsync(app.Id, default))!.Status);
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
