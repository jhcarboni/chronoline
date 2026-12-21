using System.Net.Http.Headers;
using System.Text;
using Chronoline.Modules.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Chronoline.Modules.Dispatch;

public sealed record CallbackResult(bool Success, bool Retryable, int? StatusCode, string? ResponseBody, string? Error);

/// <summary>
/// Executes HTTP callbacks. The response matters: status code and body are
/// captured for the timeline, and failures are classified for smart retry.
/// </summary>
public sealed class CallbackExecutor(
    IHttpClientFactory httpClientFactory,
    IOptions<DispatchOptions> options,
    ILogger<CallbackExecutor> logger)
{
    public const string HttpClientName = "chronoline-callbacks";

    public async Task<CallbackResult> ExecuteAsync(
        DestinationSnapshot destination, string payloadJson, CancellationToken ct = default)
    {
        var url = destination.Url
            ?? throw new InvalidOperationException("Callback destination has no URL.");
        var method = new HttpMethod(destination.HttpMethod ?? "POST");

        using var request = new HttpRequestMessage(method, url);
        request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (destination.Headers is not null)
        {
            foreach (var (name, value) in destination.Headers)
                request.Headers.TryAddWithoutValidation(name, value);
        }

        if (!string.IsNullOrWhiteSpace(destination.AuthHeaderName)
            && !string.IsNullOrWhiteSpace(destination.AuthHeaderValue))
        {
            request.Headers.TryAddWithoutValidation(destination.AuthHeaderName, destination.AuthHeaderValue);
        }

        var client = httpClientFactory.CreateClient(HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.CallbackTimeoutSeconds));

        try
        {
            using var response = await client.SendAsync(request, timeout.Token);
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            var statusCode = (int)response.StatusCode;
            var success = RetryPolicy.IsSuccessStatusCode(statusCode);

            logger.LogInformation(
                "Callback {Method} {Url} -> {StatusCode} (success: {Success})",
                method, url, statusCode, success);

            return new CallbackResult(
                success,
                Retryable: !success && RetryPolicy.IsRetryableStatusCode(statusCode),
                statusCode,
                Truncate(body),
                success ? null : $"HTTP {statusCode}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Callback {Method} {Url} timed out", method, url);
            return new CallbackResult(false, Retryable: true, null, null, "Callback timed out.");
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Callback {Method} {Url} failed with a network error", method, url);
            return new CallbackResult(false, Retryable: true, null, null, ex.Message);
        }
    }

    private static string Truncate(string value) =>
        value.Length <= 8000 ? value : value[..8000];
}
