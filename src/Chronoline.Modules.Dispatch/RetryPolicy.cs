namespace Chronoline.Modules.Dispatch;

/// <summary>
/// Smart retry classification and backoff.
///
/// Rules:
/// - 2xx: success.
/// - 408 (timeout) and 429 (too many requests): retryable.
/// - Other 4xx: not retryable — the request itself is wrong, retrying will not fix it.
/// - 5xx, network errors and timeouts: retryable.
/// Backoff is exponential with full jitter, capped at 5 minutes.
/// </summary>
public static class RetryPolicy
{
    public static bool IsSuccessStatusCode(int statusCode) => statusCode is >= 200 and < 300;

    public static bool IsRetryableStatusCode(int statusCode) =>
        statusCode == 408 || statusCode == 429 || statusCode >= 500;

    /// <summary>Delay before the next attempt. attemptNumber is 1-based (attempts already made).</summary>
    public static TimeSpan ComputeDelay(int attemptNumber, int initialDelaySeconds, Random? random = null)
    {
        var exponential = initialDelaySeconds * Math.Pow(2, Math.Max(0, attemptNumber - 1));
        var capped = Math.Min(exponential, TimeSpan.FromMinutes(5).TotalSeconds);
        var jitter = (random ?? Random.Shared).NextDouble(); // full jitter: [0, capped]
        return TimeSpan.FromSeconds(capped * jitter);
    }

    /// <summary>Whether another attempt is allowed after <paramref name="attemptsMade"/> attempts.</summary>
    public static bool CanRetry(int attemptsMade, int maxAttempts) => attemptsMade < maxAttempts;
}
