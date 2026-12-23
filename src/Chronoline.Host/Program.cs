using Chronoline.Host.Components;
using Chronoline.Host.Health;
using Chronoline.Host.Security;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Dispatch;
using Chronoline.Modules.Ingestion;
using Chronoline.Modules.Timeline;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// Shared kernel
builder.Services.AddSingleton<IClock, SystemClock>();

// Security: Data Protection, API Key auth, optional OIDC + Cookie auth, policies
builder.Services.AddChronolineSecurity(builder.Configuration);

// Modules (modular monolith: each module owns its schema and contracts)
builder.Services.AddConfigurationModule(builder.Configuration);
builder.Services.AddIngestionModule(builder.Configuration);
builder.Services.AddDispatchModule(builder.Configuration);
builder.Services.AddTimelineModule();

// Health checks (/health, /health/live, /health/ready)
builder.Services.AddChronolineHealthChecks(builder.Configuration);

// Blazor admin
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();
var securityOptions = app.Services.GetRequiredService<IOptions<SecurityOptions>>().Value;

if (!EF.IsDesignTime)
{
    if (!securityOptions.RequireAuthentication)
    {
        app.Logger.LogWarning(
            "Security:RequireAuthentication is FALSE — APIs and Admin UI are accessible without authentication. Do not use this setting in production.");
    }

    // Apply EF Core migrations for each module's schema unless disabled (e.g. when
    // migrations are applied out-of-band in production).
    if (app.Configuration.GetValue("Database:AutoMigrate", defaultValue: true))
    {
        using var scope = app.Services.CreateScope();
        var contexts = new DbContext[]
        {
            scope.ServiceProvider.GetRequiredService<ConfigurationDbContext>(),
            scope.ServiceProvider.GetRequiredService<IngestionDbContext>(),
            scope.ServiceProvider.GetRequiredService<DispatchDbContext>()
        };

        foreach (var context in contexts)
            await context.Database.MigrateAsync();
    }

    if (!string.IsNullOrWhiteSpace(securityOptions.BootstrapApiKey))
    {
        using var scope = app.Services.CreateScope();
        var apiKeys = scope.ServiceProvider.GetRequiredService<IApiKeyService>();
        await apiKeys.EnsureBootstrapKeyAsync(securityOptions.BootstrapApiKey);
    }
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

// Auth endpoints (/auth/login, /auth/logout)
app.MapAuthEndpoints(securityOptions);

// HTTP API (minimal APIs)
app.MapConfigurationEndpoints();
app.MapIngestionEndpoints();
app.MapTimelineEndpoints();
app.MapDispatchOpsEndpoints();
app.MapChronolineHealthChecks();

// Blazor admin UI
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();

public partial class Program;
