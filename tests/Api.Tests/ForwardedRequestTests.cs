using System.Net;
using System.Net.Http.Json;

namespace Api.Tests;

// Requests that came through the load balancer carry X-Forwarded-For; calls from inside the cluster do not.
public class ForwardedRequestTests
{
    private static Task<HttpResponseMessage> Send(TestApp t, HttpMethod method, string path, bool forwarded)
    {
        var request = new HttpRequestMessage(method, path);
        if (method == HttpMethod.Post) request.Content = JsonContent.Create(TestApp.ValidApplication);
        if (forwarded) request.Headers.Add("X-Forwarded-For", "203.0.113.7"); // a documentation address
        return t.Client.SendAsync(request);
    }

    [Theory]
    [InlineData("POST", "/internal/v1/applications")]
    [InlineData("POST", "/Internal/v1/applications")]
    [InlineData("GET", "/INTERNAL/v1/applications/00000000-0000-0000-0000-000000000000/status")]
    [InlineData("GET", "/internal")]
    [InlineData("GET", "/metrics")]
    [InlineData("GET", "/METRICS")]
    [InlineData("GET", "/Metrics/")]
    public async Task Through_the_load_balancer_internal_and_metrics_paths_are_not_found(string method, string path)
    {
        using var t = new TestApp();
        var response = await Send(t, new HttpMethod(method), path, forwarded: true);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("not found", await response.Content.ReadAsStringAsync());
        Assert.Empty(t.Audit.Events); // nothing was submitted
    }

    [Fact]
    public async Task Calls_from_inside_the_cluster_still_work()
    {
        using var t = new TestApp();
        Assert.Equal(HttpStatusCode.Accepted, (await Send(t, HttpMethod.Post, "/internal/v1/applications", forwarded: false)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(t, HttpMethod.Get, "/metrics", forwarded: false)).StatusCode);
    }

    [Fact]
    public async Task Staff_paths_still_work_through_the_load_balancer()
    {
        using var t = new TestApp();
        Assert.Equal(HttpStatusCode.OK, (await Send(t, HttpMethod.Get, "/staff", forwarded: true)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(t, HttpMethod.Get, "/v1/applications", forwarded: true)).StatusCode);
    }
}
