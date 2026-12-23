using System.Security.Claims;
using System.Text.Json;
using Chronoline.SharedKernel;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Chronoline.Host.Security;

public static class SecurityExtensions
{
    public static IServiceCollection AddChronolineSecurity(
        this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(SecurityOptions.SectionName);
        services.Configure<SecurityOptions>(section);
        var security = section.Get<SecurityOptions>() ?? new SecurityOptions();

        // Data Protection for encrypting callback auth secrets at rest.
        var dataProtection = services.AddDataProtection().SetApplicationName("Chronoline");
        if (!string.IsNullOrWhiteSpace(security.DataProtectionKeysPath))
        {
            dataProtection.PersistKeysToFileSystem(new DirectoryInfo(security.DataProtectionKeysPath));
        }
        services.AddSingleton<ISecretProtector, DataProtectionSecretProtector>();

        if (security.Oidc.Enabled)
        {
            if (!EF.IsDesignTime && (string.IsNullOrWhiteSpace(security.Oidc.Authority)
                                     || string.IsNullOrWhiteSpace(security.Oidc.ClientId)))
            {
                throw new InvalidOperationException(
                    "Security:Oidc:Authority and Security:Oidc:ClientId are required when Security:Oidc:Enabled is true.");
            }

            services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = OpenIdConnectDefaults.AuthenticationScheme;
            })
            .AddCookie(CookieAuthenticationDefaults.AuthenticationScheme, options =>
            {
                options.Cookie.Name = "chronoline.auth";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.LoginPath = "/auth/login";
                options.LogoutPath = "/auth/logout";
                options.AccessDeniedPath = "/access-denied";
                options.SlidingExpiration = true;
                options.Events.OnRedirectToLogin = ctx =>
                {
                    if (ctx.Request.Path.StartsWithSegments("/api"))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }
                    ctx.Response.Redirect(ctx.RedirectUri);
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = ctx =>
                {
                    if (ctx.Request.Path.StartsWithSegments("/api"))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                        return Task.CompletedTask;
                    }
                    ctx.Response.Redirect(ctx.RedirectUri);
                    return Task.CompletedTask;
                };
            })
            .AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
            {
                options.Authority = security.Oidc.Authority;
                options.ClientId = security.Oidc.ClientId;
                if (!string.IsNullOrWhiteSpace(security.Oidc.ClientSecret))
                    options.ClientSecret = security.Oidc.ClientSecret;
                options.ResponseType = security.Oidc.ResponseType;
                options.UsePkce = true;
                options.SaveTokens = true;
                options.GetClaimsFromUserInfoEndpoint = true;
                options.MapInboundClaims = false;
                options.RequireHttpsMetadata = security.Oidc.RequireHttpsMetadata;
                options.TokenValidationParameters.NameClaimType = "name";
                options.TokenValidationParameters.RoleClaimType = security.Oidc.RoleClaimType;

                options.Scope.Clear();
                foreach (var scope in security.Oidc.Scopes)
                    options.Scope.Add(scope);

                // Unpack Keycloak's realm_access.roles JSON claim into standard role claims
                // so Security:Oidc:RequiredRole works seamlessly with Keycloak as well as Auth0/Entra ID.
                options.Events.OnTokenValidated = ctx =>
                {
                    if (ctx.Principal?.Identity is ClaimsIdentity identity)
                        AddKeycloakRealmRoles(identity, security.Oidc.RoleClaimType);
                    return Task.CompletedTask;
                };
            })
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(AuthSchemes.ApiKey, null);
        }
        else
        {
            services.AddAuthentication(AuthSchemes.ApiKey)
                .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(AuthSchemes.ApiKey, null);
        }

        services.AddCascadingAuthenticationState();
        services.AddAuthorization(options => ConfigurePolicies(options, security));

        return services;
    }

    public static void ConfigurePolicies(AuthorizationOptions options, SecurityOptions security)
    {
        if (!security.RequireAuthentication)
        {
            options.AddPolicy(SecurityPolicies.EventsWrite, p => p.RequireAssertion(_ => true));
            options.AddPolicy(SecurityPolicies.TimelineRead, p => p.RequireAssertion(_ => true));
            options.AddPolicy(SecurityPolicies.Admin, p => p.RequireAssertion(_ => true));
            options.AddPolicy(SecurityPolicies.AdminUi, p => p.RequireAssertion(_ => true));
            return;
        }

        string[] apiSchemes = security.Oidc.Enabled
            ? [AuthSchemes.ApiKey, CookieAuthenticationDefaults.AuthenticationScheme]
            : [AuthSchemes.ApiKey];

        options.AddPolicy(SecurityPolicies.EventsWrite, policy =>
        {
            policy.AddAuthenticationSchemes(apiSchemes);
            policy.RequireAssertion(ctx =>
                HasApiScope(ctx.User, ApiScopes.EventsWrite)
                || IsAuthorizedOidcUser(ctx.User, security.Oidc));
        });

        options.AddPolicy(SecurityPolicies.TimelineRead, policy =>
        {
            policy.AddAuthenticationSchemes(apiSchemes);
            policy.RequireAssertion(ctx =>
                HasApiScope(ctx.User, ApiScopes.TimelineRead)
                || IsAuthorizedOidcUser(ctx.User, security.Oidc));
        });

        options.AddPolicy(SecurityPolicies.Admin, policy =>
        {
            policy.AddAuthenticationSchemes(apiSchemes);
            policy.RequireAssertion(ctx =>
                HasApiScope(ctx.User, ApiScopes.Admin)
                || IsAuthorizedOidcUser(ctx.User, security.Oidc));
        });

        if (security.Oidc.Enabled)
        {
            options.AddPolicy(SecurityPolicies.AdminUi, policy =>
            {
                policy.AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme);
                policy.RequireAssertion(ctx => IsAuthorizedOidcUser(ctx.User, security.Oidc));
            });
        }
        else
        {
            // Fail closed: when RequireAuthentication=true and OIDC is not configured,
            // do not leave the Blazor admin UI open anonymously.
            options.AddPolicy(SecurityPolicies.AdminUi, policy => policy.RequireAssertion(_ => false));
        }
    }

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app, SecurityOptions security)
    {
        app.MapGet("/auth/login", (string? returnUrl, HttpContext http) =>
        {
            if (!security.Oidc.Enabled)
                return Results.Problem(
                    title: "OIDC authentication is not configured",
                    detail: "Enable Security:Oidc in configuration to sign in to the admin UI.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);

            var target = SanitizeReturnUrl(returnUrl);
            return Results.Challenge(
                new AuthenticationProperties { RedirectUri = target },
                [OpenIdConnectDefaults.AuthenticationScheme]);
        }).AllowAnonymous();

        app.MapPost("/auth/logout", () =>
        {
            if (!security.Oidc.Enabled)
                return Results.Redirect("/");

            return Results.SignOut(
                new AuthenticationProperties { RedirectUri = "/" },
                [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme]);
        });

        return app;
    }

    public static bool HasApiScope(ClaimsPrincipal user, string requiredScope)
    {
        if (user.Identity?.IsAuthenticated != true)
            return false;

        if (!string.Equals(user.Identity.AuthenticationType, AuthSchemes.ApiKey, StringComparison.Ordinal))
            return false;

        return user.Claims.Any(c =>
            c.Type == "scope"
            && (string.Equals(c.Value, requiredScope, StringComparison.OrdinalIgnoreCase)
                || string.Equals(c.Value, ApiScopes.Admin, StringComparison.OrdinalIgnoreCase)));
    }

    public static bool IsAuthorizedOidcUser(ClaimsPrincipal user, OidcOptions oidc)
    {
        if (!oidc.Enabled || user.Identity?.IsAuthenticated != true)
            return false;

        if (string.Equals(user.Identity.AuthenticationType, AuthSchemes.ApiKey, StringComparison.Ordinal))
            return false;

        if (string.IsNullOrWhiteSpace(oidc.RequiredRole))
            return true;

        return user.IsInRole(oidc.RequiredRole)
               || user.Claims.Any(c =>
                   (c.Type == oidc.RoleClaimType || c.Type == ClaimTypes.Role || c.Type == "role" || c.Type == "roles")
                   && string.Equals(c.Value, oidc.RequiredRole, StringComparison.OrdinalIgnoreCase));
    }

    public static void AddKeycloakRealmRoles(ClaimsIdentity identity, string roleClaimType)
    {
        var realmAccess = identity.FindFirst("realm_access")?.Value;
        if (string.IsNullOrWhiteSpace(realmAccess))
            return;

        try
        {
            using var doc = JsonDocument.Parse(realmAccess);
            if (!doc.RootElement.TryGetProperty("roles", out var rolesElement)
                || rolesElement.ValueKind != JsonValueKind.Array)
                return;

            foreach (var role in rolesElement.EnumerateArray())
            {
                var roleName = role.GetString();
                if (!string.IsNullOrWhiteSpace(roleName)
                    && !identity.HasClaim(roleClaimType, roleName))
                {
                    identity.AddClaim(new Claim(roleClaimType, roleName));
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed realm_access claims.
        }
    }

    private static string SanitizeReturnUrl(string? returnUrl)
    {
        if (string.IsNullOrWhiteSpace(returnUrl))
            return "/";
        if (returnUrl.StartsWith('/') && !returnUrl.StartsWith("//", StringComparison.Ordinal)
            && !returnUrl.StartsWith("/\\", StringComparison.Ordinal))
            return returnUrl;
        return "/";
    }
}
