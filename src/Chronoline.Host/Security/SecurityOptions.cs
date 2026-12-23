namespace Chronoline.Host.Security;

public sealed class SecurityOptions
{
    public const string SectionName = "Security";

    /// <summary>
    /// When true (default), API endpoints require a valid API key or OIDC
    /// session and the Blazor admin requires OIDC authentication.
    /// Set to false only for local development without authentication.
    /// </summary>
    public bool RequireAuthentication { get; set; } = true;

    /// <summary>
    /// Optional admin API key seeded idempotently on startup (typically via
    /// environment variable Security__BootstrapApiKey).
    /// </summary>
    public string? BootstrapApiKey { get; set; }

    /// <summary>
    /// Optional directory path where ASP.NET Core Data Protection keys are
    /// persisted across container restarts / replicas.
    /// </summary>
    public string? DataProtectionKeysPath { get; set; }

    public OidcOptions Oidc { get; set; } = new();
}

public sealed class OidcOptions
{
    public bool Enabled { get; set; }
    public string Authority { get; set; } = string.Empty;
    public string ClientId { get; set; } = string.Empty;
    public string? ClientSecret { get; set; }
    public string ResponseType { get; set; } = "code";
    public string[] Scopes { get; set; } = ["openid", "profile", "email"];

    /// <summary>
    /// Optional role required to access the admin UI and admin APIs via OIDC
    /// (for example "chronoline-admin"). Leave empty to allow any authenticated
    /// OIDC user from the configured authority/client.
    /// </summary>
    public string? RequiredRole { get; set; }

    /// <summary>Claim type carrying user roles (e.g. "roles", "role", or Keycloak realm_access).</summary>
    public string RoleClaimType { get; set; } = "roles";

    public bool RequireHttpsMetadata { get; set; } = true;
}
