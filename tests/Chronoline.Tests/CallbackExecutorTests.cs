using System.Net;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Dispatch;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Chronoline.Tests;

public class CallbackExecutorTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class NullSecretProvider : IDestinationSecretProvider
    {
        public Task<DestinationAuthHeader?> GetAuthHeaderAsync(Guid destinationId, CancellationToken ct = default) =>
            Task.FromResult<DestinationAuthHeader?>(null);
    }

    private static DestinationSnapshot CallbackSnapshot(
        string? url = "https://hooks.example.com/events",
        string? method = "POST",
        IReadOnlyDictionary<string, string>? headers = null) => new(
            Guid.NewGuid(), "erp-hook", DestinationKind.Callback, null, null, null,
            url, method, headers, null, MaxAttempts: 5, InitialRetryDelaySeconds: 5);

    [Theory]
    [InlineData(HttpStatusCode.OK, true, false)]
    [InlineData(HttpStatusCode.Created, true, false)]
    [InlineData(HttpStatusCode.NoContent, true, false)]
    [InlineData(HttpStatusCode.BadRequest, false, false)]
    [InlineData(HttpStatusCode.Unauthorized, false, false)]
    [InlineData(HttpStatusCode.NotFound, false, false)]
    [InlineData(HttpStatusCode.UnprocessableEntity, false, false)]
    [InlineData(HttpStatusCode.RequestTimeout, false, true)]
    [InlineData(HttpStatusCode.TooManyRequests, false, true)]
    [InlineData(HttpStatusCode.InternalServerError, false, true)]
    [InlineData(HttpStatusCode.BadGateway, false, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false, true)]
    public async Task ExecuteAsync_classifies_http_status_codes_for_smart_retry(
        HttpStatusCode statusCode, bool expectedSuccess, bool expectedRetryable)
    {
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(statusCode)
        {
            Content = new StringContent("body-content")
        }));
        using var client = new HttpClient(handler);
        var executor = new CallbackExecutor(
            new SingleClientFactory(client),
            new NullSecretProvider(),
            Options.Create(new DispatchOptions()),
            NullLogger<CallbackExecutor>.Instance);

        var result = await executor.ExecuteAsync(CallbackSnapshot(), """{"ok":true}""");

        Assert.Equal(expectedSuccess, result.Success);
        Assert.Equal(expectedRetryable, result.Retryable);
        Assert.Equal((int)statusCode, result.StatusCode);
        Assert.Equal("body-content", result.ResponseBody);
        if (expectedSuccess)
            Assert.Null(result.Error);
        else
            Assert.Equal($"HTTP {(int)statusCode}", result.Error);
    }

    [Fact]
    public async Task ExecuteAsync_forwards_method_headers_payload_and_truncates_large_response_body()
    {
        HttpMethod? capturedMethod = null;
        string? capturedCustomHeader = null;
        string? capturedBody = null;
        var largeResponse = new string('x', 9500);

        var handler = new StubHttpMessageHandler(async (req, ct) =>
        {
            capturedMethod = req.Method;
            capturedCustomHeader = req.Headers.GetValues("X-Tenant").Single();
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(largeResponse)
            };
        });

        using var client = new HttpClient(handler);
        var executor = new CallbackExecutor(
            new SingleClientFactory(client),
            new NullSecretProvider(),
            Options.Create(new DispatchOptions()),
            NullLogger<CallbackExecutor>.Instance);

        var snapshot = CallbackSnapshot(
            method: "PUT",
            headers: new Dictionary<string, string> { ["X-Tenant"] = "acme" });

        var result = await executor.ExecuteAsync(snapshot, """{"orderId":42}""");

        Assert.True(result.Success);
        Assert.Equal(HttpMethod.Put, capturedMethod);
        Assert.Equal("acme", capturedCustomHeader);
        Assert.Equal("""{"orderId":42}""", capturedBody);
        Assert.Equal(8000, result.ResponseBody?.Length);
    }

    [Fact]
    public async Task ExecuteAsync_handles_network_errors_and_timeouts_as_retryable()
    {
        var networkHandler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException("DNS lookup failed"));
        using var netClient = new HttpClient(networkHandler);
        var netExecutor = new CallbackExecutor(
            new SingleClientFactory(netClient),
            new NullSecretProvider(),
            Options.Create(new DispatchOptions()),
            NullLogger<CallbackExecutor>.Instance);

        var netResult = await netExecutor.ExecuteAsync(CallbackSnapshot(), "{}");
        Assert.False(netResult.Success);
        Assert.True(netResult.Retryable);
        Assert.Null(netResult.StatusCode);
        Assert.Equal("DNS lookup failed", netResult.Error);

        var timeoutHandler = new StubHttpMessageHandler(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var timeoutClient = new HttpClient(timeoutHandler);
        var timeoutExecutor = new CallbackExecutor(
            new SingleClientFactory(timeoutClient),
            new NullSecretProvider(),
            Options.Create(new DispatchOptions { CallbackTimeoutSeconds = 1 }),
            NullLogger<CallbackExecutor>.Instance);

        var timeoutResult = await timeoutExecutor.ExecuteAsync(CallbackSnapshot(), "{}");
        Assert.False(timeoutResult.Success);
        Assert.True(timeoutResult.Retryable);
        Assert.Equal("Callback timed out.", timeoutResult.Error);
    }

    [Fact]
    public async Task ExecuteAsync_throws_when_url_is_missing()
    {
        using var client = new HttpClient(new StubHttpMessageHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
        var executor = new CallbackExecutor(
            new SingleClientFactory(client),
            new NullSecretProvider(),
            Options.Create(new DispatchOptions()),
            NullLogger<CallbackExecutor>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            executor.ExecuteAsync(CallbackSnapshot(url: null), "{}"));
    }
}
