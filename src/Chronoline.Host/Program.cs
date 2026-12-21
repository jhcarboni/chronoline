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

// Scaffold convenience: create each module's schema/tables if missing.
// (EnsureCreated alone does not work with several contexts sharing one
// database: only the first context would create its tables.)
// TODO: replace with EF Core migrations before production use.
using (var scope = app.Services.CreateScope())
{
    var moduleSchemas = new (Type ContextType, string Schema)[]
    {
        (typeof(ConfigurationDbContext), "configuration"),
        (typeof(IngestionDbContext), "ingestion"),
        (typeof(DispatchDbContext), "dispatch")
    };

    foreach (var (contextType, schema) in moduleSchemas)
    {
        var context = (DbContext)scope.ServiceProvider.GetRequiredService(contextType);
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync();
        try
        {
            await using var check = connection.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM information_schema.schemata WHERE schema_name = @schema";
            var parameter = check.CreateParameter();
            parameter.ParameterName = "@schema";
            parameter.Value = schema;
            check.Parameters.Add(parameter);
            var exists = Convert.ToInt64(await check.ExecuteScalarAsync()) > 0;

            if (!exists)
            {
                await using var create = connection.CreateCommand();
                create.CommandText = context.Database.GenerateCreateScript();
                await create.ExecuteNonQueryAsync();
            }
        }
        finally
        {
            await connection.CloseAsync();
        }
    }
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
