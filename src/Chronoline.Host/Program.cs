using Chronoline.Host.Components;
using Chronoline.Modules.Configuration;
using Chronoline.Modules.Dispatch;
using Chronoline.Modules.Ingestion;
using Chronoline.Modules.Timeline;
using Chronoline.SharedKernel;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Shared kernel
builder.Services.AddSingleton<IClock, SystemClock>();

// Modules (modular monolith: each module owns its schema and contracts)
builder.Services.AddConfigurationModule(builder.Configuration);
builder.Services.AddIngestionModule(builder.Configuration);
builder.Services.AddDispatchModule(builder.Configuration);
builder.Services.AddTimelineModule();

// Blazor admin
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

var app = builder.Build();

// Apply EF Core migrations for each module's schema unless disabled (e.g. when
// migrations are applied out-of-band in production) or running design-time tools.
if (!EF.IsDesignTime && app.Configuration.GetValue("Database:AutoMigrate", defaultValue: true))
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

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}

app.UseStaticFiles();
app.UseAntiforgery();

// HTTP API (minimal APIs)
app.MapConfigurationEndpoints();
app.MapIngestionEndpoints();
app.MapTimelineEndpoints();
app.MapDispatchOpsEndpoints();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

// Blazor admin UI
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
