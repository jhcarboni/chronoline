using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Chronoline.Modules.Dispatch;

public static class DispatchModule
{
    public static IServiceCollection AddDispatchModule(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<DispatchDbContext>(options =>
            options.UseNpgsql(configuration.GetConnectionString("Chronoline")));

        services.Configure<RabbitMqOptions>(configuration.GetSection(RabbitMqOptions.SectionName));
        services.Configure<DispatchOptions>(configuration.GetSection(DispatchOptions.SectionName));

        services.AddHttpClient(CallbackExecutor.HttpClientName);
        services.AddSingleton<IMessageBroker, RabbitMqMessageBroker>();
        services.AddScoped<CallbackExecutor>();
        services.AddScoped<IAttemptQuery, AttemptQuery>();
        services.AddHostedService<OutboxWorker>();
        return services;
    }
}
