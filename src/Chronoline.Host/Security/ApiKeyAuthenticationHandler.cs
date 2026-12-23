using System.Security.Claims;
using System.Text.Encodings.Web;
using Chronoline.Modules.Configuration;
using Chronoline.SharedKernel;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Chronoline.Host.Security;

/// <summary>
/// Authenticates API requests using either the <c>X-Api-Key</c> header or
/// <c>Authorization: Bearer &lt;key&gt;</c>. Returns NoResult when no API key
/// header is supplied so multi-scheme policies can fall through to OIDC cookies.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string HeaderName = "X-Api-Key";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var rawKey = ExtractKey(Request);
        if (string.IsNullOrWhiteSpace(rawKey))
            return AuthenticateResult.NoResult();

        var apiKeyService = Context.RequestServices.GetRequiredService<IApiKeyService>();
        var validated = await apiKeyService.ValidateAsync(rawKey, Context.RequestAborted);
        if (validated is null)
            return AuthenticateResult.Fail("Invalid, revoked, or expired API key.");

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, validated.Id.ToString()),
            new(ClaimTypes.Name, validated.Name),
            new("auth_method", "api_key")
        };

        foreach (var scope in validated.Scopes)
            claims.Add(new Claim("scope", scope));

        var identity = new ClaimsIdentity(claims, AuthSchemes.ApiKey);
        var principal = new ClaimsPrincipal(identity);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, AuthSchemes.ApiKey));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "ApiKey";
        return Task.CompletedTask;
    }

    private static string? ExtractKey(HttpRequest request)
    {
        if (request.Headers.TryGetValue(HeaderName, out var headerValues))
        {
            var value = headerValues.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        if (request.Headers.TryGetValue("Authorization", out var authValues))
        {
            var auth = authValues.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(auth)
                && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return auth["Bearer ".Length..].Trim();
            }
        }

        return null;
    }
}
