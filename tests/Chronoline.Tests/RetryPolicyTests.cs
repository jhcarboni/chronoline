using Chronoline.Modules.Dispatch;
using Xunit;

namespace Chronoline.Tests;

public class RetryPolicyTests
{
    [Theory]
    [InlineData(200, true)]
    [InlineData(201, true)]
    [InlineData(204, true)]
    [InlineData(301, false)]
    [InlineData(400, false)]
    [InlineData(500, false)]
    public void Success_is_2xx_only(int statusCode, bool expected) =>
        Assert.Equal(expected, RetryPolicy.IsSuccessStatusCode(statusCode));

    [Theory]
    [InlineData(400, false)] // bad request: retrying will not fix it
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(404, false)]
    [InlineData(422, false)]
    [InlineData(408, true)]  // request timeout
    [InlineData(429, true)]  // too many requests
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    public void Retryable_status_codes(int statusCode, bool expected) =>
        Assert.Equal(expected, RetryPolicy.IsRetryableStatusCode(statusCode));

    [Fact]
    public void Backoff_grows_exponentially_and_is_capped()
    {
        var random = new Random(42);
        var first = RetryPolicy.ComputeDelay(1, initialDelaySeconds: 5, random);
        var later = RetryPolicy.ComputeDelay(6, initialDelaySeconds: 5, random);
        var huge = RetryPolicy.ComputeDelay(30, initialDelaySeconds: 60, random);

        Assert.True(first <= TimeSpan.FromSeconds(5));
        Assert.True(later <= TimeSpan.FromSeconds(5 * 32));
        Assert.True(huge <= TimeSpan.FromMinutes(5));
    }

    [Theory]
    [InlineData(1, 5, true)]
    [InlineData(4, 5, true)]
    [InlineData(5, 5, false)]
    [InlineData(1, 1, false)]
    public void CanRetry_respects_max_attempts(int attemptsMade, int maxAttempts, bool expected) =>
        Assert.Equal(expected, RetryPolicy.CanRetry(attemptsMade, maxAttempts));
}
