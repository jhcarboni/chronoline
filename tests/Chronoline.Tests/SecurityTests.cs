using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Chronoline.Host.Security;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Dispatch;
using Chronoline.SharedKernel;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Chronoline.Tests;

public class SecurityTests
{
    private sealed class MutableClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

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

    private sealed class StubSecretProvider(DestinationAuthHeader? header) : IDestinationSecretProvider
    {
        public Task<DestinationAuthHeader?> GetAuthHeaderAsync(Guid destinationId, CancellationToken ct = default) =>
            Task.FromResult(header);
    }

    private static ConfigurationDbContext CreateConfigDb() => new(
        new DbContextOptionsBuilder<ConfigurationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

    // ---- Secret encryption & dispatch-time resolution ----

    [Fact]
    public void DataProtectionSecretProtector_encrypts_and_roundtrips_and_supports_legacy_plaintext()
    {
        var protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());

        var encrypted = protector.Protect("Bearer super-secret-token");
        Assert.StartsWith("dp:", encrypted);
        Assert.DoesNotContain("super-secret-token", encrypted);
        Assert.Equal("Bearer super-secret-token", protector.Unprotect(encrypted));

        // Legacy unprefixed plaintext values still read back cleanly.
        Assert.Equal("legacy-plaintext", protector.Unprotect("legacy-plaintext"));
    }

    [Fact]
    public async Task ConfigurationService_encrypts_auth_header_and_omits_it_from_outbox_snapshot()
    {
        await using var db = CreateConfigDb();
        var protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var service = new ConfigurationService(
            db,
            new SystemClock(),
            protector,
            Options.Create(new CallbackSecurityOptions { AllowPrivateCallbackAddresses = false }));

        var eventType = await service.CreateEventTypeAsync(new CreateEventTypeRequest("orders", "order.paid", null));
        var destination = await service.AddDestinationAsync(eventType.Id, new CreateDestinationRequest(
            Name: "erp-hook",
            Kind: DestinationKind.Callback,
            Broker: null,
            Exchange: null,
            RoutingKey: null,
            Url: "https://hooks.example.com/order-paid",
            HttpMethod: "POST",
            Headers: null,
            AuthHeaderName: "Authorization",
            AuthHeaderValue: "Bearer top-secret-123"));

        Assert.NotNull(destination);
        Assert.True(destination.HasAuthHeaderValue);

        // Database row must contain encrypted ciphertext, never the plaintext token.
        var stored = await db.Destinations.SingleAsync();
        Assert.StartsWith("dp:", stored.AuthHeaderValue);
        Assert.DoesNotContain("top-secret-123", stored.AuthHeaderValue);

        // Snapshot serialized into outbox must never contain the secret.
        var snapshots = await service.GetDestinationsAsync("orders", "order.paid");
        var snapshot = Assert.Single(snapshots);
        Assert.True(snapshot.HasAuthHeader);
        var serialized = JsonSerializer.Serialize(snapshot);
        Assert.DoesNotContain("top-secret-123", serialized);
        Assert.DoesNotContain(stored.AuthHeaderValue!, serialized);

        // Secret provider decrypts on demand by DestinationId.
        var resolved = await service.GetAuthHeaderAsync(snapshot.DestinationId);
        Assert.NotNull(resolved);
        Assert.Equal("Authorization", resolved.Name);
        Assert.Equal("Bearer top-secret-123", resolved.Value);
    }

    [Fact]
    public async Task CallbackExecutor_resolves_auth_header_at_dispatch_time()
    {
        string? capturedAuth = null;
        var handler = new StubHttpMessageHandler((req, _) =>
        {
            if (req.Headers.TryGetValues("Authorization", out var values))
                capturedAuth = values.FirstOrDefault();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"ok":true}""")
            });
        });

        using var client = new HttpClient(handler);
        var executor = new CallbackExecutor(
            new SingleClientFactory(client),
            new StubSecretProvider(new DestinationAuthHeader("Authorization", "Bearer rotated-token")),
            Options.Create(new DispatchOptions { AllowPrivateCallbackAddresses = false }),
            NullLogger<CallbackExecutor>.Instance);

        var snapshot = new DestinationSnapshot(
            Guid.NewGuid(), "erp-hook", DestinationKind.Callback, null, null, null,
            "https://hooks.example.com/events", "POST", null, "Authorization",
            MaxAttempts: 3, InitialRetryDelaySeconds: 5, HasAuthHeader: true);

        var result = await executor.ExecuteAsync(snapshot, """{"id":1}""");

        Assert.True(result.Success);
        Assert.Equal("Bearer rotated-token", capturedAuth);
    }

    [Fact]
    public async Task CallbackExecutor_fails_non_retryable_when_expected_auth_secret_is_missing()
    {
        var called = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var client = new HttpClient(handler);
        var executor = new CallbackExecutor(
            new SingleClientFactory(client),
            new StubSecretProvider(null),
            Options.Create(new DispatchOptions { AllowPrivateCallbackAddresses = false }),
            NullLogger<CallbackExecutor>.Instance);

        var snapshot = new DestinationSnapshot(
            Guid.NewGuid(), "deleted-hook", DestinationKind.Callback, null, null, null,
            "https://hooks.example.com/events", "POST", null, "Authorization",
            MaxAttempts: 3, InitialRetryDelaySeconds: 5, HasAuthHeader: true);

        var result = await executor.ExecuteAsync(snapshot, """{"id":1}""");

        Assert.False(called);
        Assert.False(result.Success);
        Assert.False(result.Retryable);
    }

    // ---- SSRF protection ----

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("192.168.1.10", true)]
    [InlineData("169.254.169.254", true)] // AWS/GCP/Azure metadata
    [InlineData("100.64.0.1", true)]      // CGNAT
    [InlineData("0.0.0.0", true)]
    [InlineData("224.0.0.1", true)]       // Multicast
    [InlineData("::1", true)]
    [InlineData("fc00::1", true)]         // IPv6 ULA
    [InlineData("fd12:3456::1", true)]    // IPv6 ULA
    [InlineData("fe80::1", true)]         // IPv6 link-local
    [InlineData("::ffff:127.0.0.1", true)]
    [InlineData("::ffff:169.254.169.254", true)]
    [InlineData("64:ff9b::10.0.0.1", true)] // NAT64 embedded private IPv4
    [InlineData("1.1.1.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("93.184.216.34", false)]
    [InlineData("2606:2800:220:1:248:1893:25c8:1946", false)]
    public void CallbackUrlGuard_classifies_ip_addresses(string ipText, bool expectedBlocked)
    {
        var ip = IPAddress.Parse(ipText);
        Assert.Equal(expectedBlocked, CallbackUrlGuard.IsBlockedAddress(ip));
    }

    [Theory]
    [InlineData("http://localhost/hook")]
    [InlineData("http://sub.localhost/hook")]
    [InlineData("http://metadata.google.internal/computeMetadata/v1/")]
    [InlineData("http://127.0.0.1:8080/hook")]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://10.0.0.5/hook")]
    [InlineData("http://[::1]/hook")]
    public void CallbackUrlGuard_blocks_private_urls_when_disallowed(string url)
    {
        Assert.Throws<ArgumentException>(() => CallbackUrlGuard.ValidateUrl(url, allowPrivateAddresses: false));
        // Allowed explicitly when opted in (e.g. local development).
        CallbackUrlGuard.ValidateUrl(url, allowPrivateAddresses: true);
    }

    [Fact]
    public async Task CallbackExecutor_blocks_private_url_as_non_retryable_without_sending()
    {
        var called = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            called = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        using var client = new HttpClient(handler);
        var executor = new CallbackExecutor(
            new SingleClientFactory(client),
            new StubSecretProvider(null),
            Options.Create(new DispatchOptions { AllowPrivateCallbackAddresses = false }),
            NullLogger<CallbackExecutor>.Instance);

        var snapshot = new DestinationSnapshot(
            Guid.NewGuid(), "ssrf-attempt", DestinationKind.Callback, null, null, null,
            "http://169.254.169.254/latest/meta-data/", "GET", null, null,
            MaxAttempts: 5, InitialRetryDelaySeconds: 5);

        var result = await executor.ExecuteAsync(snapshot, "{}");

        Assert.False(called);
        Assert.False(result.Success);
        Assert.False(result.Retryable);
    }

    [Fact]
    public async Task CallbackExecutor_treats_connect_callback_ssrf_block_as_non_retryable()
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            throw new HttpRequestException(
                "Connection refused",
                new BlockedCallbackAddressException("Callback host 'evil.example' resolved to blocked address '10.0.0.1'.")));

        using var client = new HttpClient(handler);
        var executor = new CallbackExecutor(
            new SingleClientFactory(client),
            new StubSecretProvider(null),
            Options.Create(new DispatchOptions { AllowPrivateCallbackAddresses = false }),
            NullLogger<CallbackExecutor>.Instance);

        var snapshot = new DestinationSnapshot(
            Guid.NewGuid(), "rebinding-attempt", DestinationKind.Callback, null, null, null,
            "https://evil.example/hook", "POST", null, null,
            MaxAttempts: 5, InitialRetryDelaySeconds: 5);

        var result = await executor.ExecuteAsync(snapshot, "{}");

        Assert.False(result.Success);
        Assert.False(result.Retryable);
        Assert.Contains("blocked address", result.Error);
    }

    // ---- API Keys ----

    [Fact]
    public async Task ApiKeyService_creates_hashed_keys_validates_revokes_and_enforces_expiry()
    {
        await using var db = CreateConfigDb();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        var service = new ApiKeyService(db, clock, NullLogger<ApiKeyService>.Instance);

        var created = await service.CreateAsync(new CreateApiKeyRequest(
            Name: "orders-svc",
            Scopes: [ApiScopes.EventsWrite, ApiScopes.TimelineRead],
            ExpiresAt: clock.UtcNow.AddDays(1)));

        Assert.StartsWith("chr_", created.PlaintextKey);
        var stored = await db.ApiKeys.SingleAsync();
        Assert.NotEqual(created.PlaintextKey, stored.KeyHash);
        Assert.Equal(ApiKeyService.HashKey(created.PlaintextKey), stored.KeyHash);

        // Valid key succeeds and touches LastUsedAt.
        var valid = await service.ValidateAsync(created.PlaintextKey);
        Assert.NotNull(valid);
        Assert.Equal("orders-svc", valid.Name);
        Assert.Contains(ApiScopes.EventsWrite, valid.Scopes);
        Assert.Contains(ApiScopes.TimelineRead, valid.Scopes);

        // Wrong key fails.
        Assert.Null(await service.ValidateAsync("chr_wrong_key"));

        // Expired key fails.
        clock.UtcNow = clock.UtcNow.AddDays(2);
        Assert.Null(await service.ValidateAsync(created.PlaintextKey));

        // Reset clock, then revoke key -> must fail.
        clock.UtcNow = clock.UtcNow.AddDays(-2);
        Assert.True(await service.RevokeAsync(created.Key.Id));
        Assert.False(await service.RevokeAsync(created.Key.Id));
        Assert.Null(await service.ValidateAsync(created.PlaintextKey));
    }

    [Fact]
    public async Task ApiKeyService_rejects_unknown_or_empty_scopes()
    {
        await using var db = CreateConfigDb();
        var service = new ApiKeyService(db, new SystemClock(), NullLogger<ApiKeyService>.Instance);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateAsync(new CreateApiKeyRequest("bad", [])));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateAsync(new CreateApiKeyRequest("bad", ["superuser"])));
    }

    [Fact]
    public async Task ApiKeyService_bootstrap_seed_is_idempotent()
    {
        await using var db = CreateConfigDb();
        var service = new ApiKeyService(db, new SystemClock(), NullLogger<ApiKeyService>.Instance);

        await service.EnsureBootstrapKeyAsync("chr_bootstrap_secret_value");
        await service.EnsureBootstrapKeyAsync("chr_bootstrap_secret_value");

        var keys = await service.ListAsync();
        var key = Assert.Single(keys);
        Assert.Equal("bootstrap", key.Name);
        Assert.Contains(ApiScopes.Admin, key.Scopes);

        var validated = await service.ValidateAsync("chr_bootstrap_secret_value");
        Assert.NotNull(validated);
        Assert.Contains(ApiScopes.Admin, validated.Scopes);
    }

    // ---- Authorization policies & OIDC role helpers ----

    [Fact]
    public void HasApiScope_respects_scopes_and_admin_wildcard()
    {
        var writer = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("scope", ApiScopes.EventsWrite)], AuthSchemes.ApiKey));
        var admin = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("scope", ApiScopes.Admin)], AuthSchemes.ApiKey));
        var oidcUser = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("scope", ApiScopes.Admin)], CookieAuthenticationDefaults.AuthenticationScheme));

        Assert.True(SecurityExtensions.HasApiScope(writer, ApiScopes.EventsWrite));
        Assert.False(SecurityExtensions.HasApiScope(writer, ApiScopes.TimelineRead));
        Assert.False(SecurityExtensions.HasApiScope(writer, ApiScopes.Admin));

        Assert.True(SecurityExtensions.HasApiScope(admin, ApiScopes.EventsWrite));
        Assert.True(SecurityExtensions.HasApiScope(admin, ApiScopes.TimelineRead));
        Assert.True(SecurityExtensions.HasApiScope(admin, ApiScopes.Admin));

        // Non-ApiKey principals are evaluated via OIDC policy, not HasApiScope.
        Assert.False(SecurityExtensions.HasApiScope(oidcUser, ApiScopes.Admin));
    }

    [Fact]
    public void IsAuthorizedOidcUser_and_keycloak_realm_roles_work()
    {
        var identity = new ClaimsIdentity(
            [new Claim("realm_access", """{"roles":["chronoline-admin","offline_access"]}""")],
            CookieAuthenticationDefaults.AuthenticationScheme);
        SecurityExtensions.AddKeycloakRealmRoles(identity, "roles");
        var user = new ClaimsPrincipal(identity);

        var enabledWithRole = new OidcOptions { Enabled = true, RequiredRole = "chronoline-admin", RoleClaimType = "roles" };
        var enabledWrongRole = new OidcOptions { Enabled = true, RequiredRole = "other-role", RoleClaimType = "roles" };
        var disabled = new OidcOptions { Enabled = false };

        Assert.True(SecurityExtensions.IsAuthorizedOidcUser(user, enabledWithRole));
        Assert.False(SecurityExtensions.IsAuthorizedOidcUser(user, enabledWrongRole));
        Assert.False(SecurityExtensions.IsAuthorizedOidcUser(user, disabled));
    }
}
