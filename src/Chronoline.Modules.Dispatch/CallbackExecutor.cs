using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using Chronoline.Modules.Configuration;
using Chronoline.SharedKernel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Chronoline.Modules.Dispatch;

public sealed record CallbackResult(bool Success, bool Retryable, int? StatusCode, string? ResponseBody, string? Error);

/// <summary>Thrown when a callback URL or resolved IP address violates SSRF rules.</summary>
public sealed class BlockedCallbackAddressException(string message) : Exception(message);

/// <summary>
/// Executes HTTP callbacks. The response matters: status code and body are
/// captured for the timeline, and failures are classified for smart retry.
/// Auth credentials are resolved by DestinationId at dispatch time (never
/// persisted in the outbox), and private/local addresses are blocked by default
/// to protect against SSRF and DNS rebinding.
/// </summary>
public sealed class CallbackExecutor(
    IHttpClientFactory httpClientFactory,
    IDestinationSecretProvider secretProvider,
    IOptions<DispatchOptions> options,
    ILogger<CallbackExecutor> logger)
{
    public const string HttpClientName = "chronoline-callbacks";

    public async Task<CallbackResult> ExecuteAsync(
        DestinationSnapshot destination, string payloadJson, CancellationToken ct = default)
    {
        var url = destination.Url
            ?? throw new InvalidOperationException("Callback destination has no URL.");

        try
        {
            CallbackUrlGuard.ValidateUrl(url, options.Value.AllowPrivateCallbackAddresses);
        }
        catch (ArgumentException ex)
        {
            logger.LogWarning(
                "Blocked callback to {Url} for destination {Destination}: {Reason}",
                url, destination.Name, ex.Message);
            return new CallbackResult(false, Retryable: false, null, null, ex.Message);
        }

        var method = new HttpMethod(destination.HttpMethod ?? "POST");

        using var request = new HttpRequestMessage(method, url);
        request.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (destination.Headers is not null)
        {
            foreach (var (name, value) in destination.Headers)
                request.Headers.TryAddWithoutValidation(name, value);
        }

        if (destination.HasAuthHeader || !string.IsNullOrWhiteSpace(destination.AuthHeaderName))
        {
            var authHeader = await secretProvider.GetAuthHeaderAsync(destination.DestinationId, ct);
            if (authHeader is not null)
            {
                request.Headers.TryAddWithoutValidation(authHeader.Name, authHeader.Value);
            }
            else if (destination.HasAuthHeader)
            {
                logger.LogWarning(
                    "Auth credentials for destination {DestinationId} ({Destination}) could not be resolved; aborting callback",
                    destination.DestinationId, destination.Name);
                return new CallbackResult(
                    false, Retryable: false, null, null,
                    "Destination authentication credentials are no longer available.");
            }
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
        catch (BlockedCallbackAddressException ex)
        {
            logger.LogWarning("Callback {Method} {Url} blocked by SSRF guard: {Reason}", method, url, ex.Message);
            return new CallbackResult(false, Retryable: false, null, null, ex.Message);
        }
        catch (HttpRequestException ex) when (FindBlockedException(ex) is { } blocked)
        {
            logger.LogWarning("Callback {Method} {Url} blocked by SSRF guard: {Reason}", method, url, blocked.Message);
            return new CallbackResult(false, Retryable: false, null, null, blocked.Message);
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

    /// <summary>
    /// Creates the primary <see cref="SocketsHttpHandler"/> for callbacks with
    /// redirects disabled and DNS/IP SSRF enforcement at TCP connect time
    /// (preventing DNS rebinding and 3xx redirect bypasses).
    /// </summary>
    public static SocketsHttpHandler CreateHttpMessageHandler(DispatchOptions options) => new()
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            if (!options.AllowPrivateCallbackAddresses && CallbackUrlGuard.IsBlockedHostName(host))
            {
                throw new BlockedCallbackAddressException(
                    $"Callback host '{host}' is blocked because private/local addresses are not allowed.");
            }

            IPAddress[] addresses;
            if (IPAddress.TryParse(host, out var literalIp))
            {
                addresses = [literalIp];
            }
            else
            {
                addresses = await Dns.GetHostAddressesAsync(host, ct);
                if (addresses.Length == 0)
                    throw new SocketException((int)SocketError.HostNotFound);
            }

            if (!options.AllowPrivateCallbackAddresses)
            {
                foreach (var ip in addresses)
                {
                    if (CallbackUrlGuard.IsBlockedAddress(ip))
                    {
                        throw new BlockedCallbackAddressException(
                            $"Callback host '{host}' resolved to blocked address '{ip}'.");
                    }
                }
            }

            // Connect directly to the already-validated IP addresses so DNS
            // cannot rebind between validation and socket connection.
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    };

    private static BlockedCallbackAddressException? FindBlockedException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is BlockedCallbackAddressException blocked)
                return blocked;
        }
        return null;
    }

    private static string Truncate(string value) =>
        value.Length <= 8000 ? value : value[..8000];
}
