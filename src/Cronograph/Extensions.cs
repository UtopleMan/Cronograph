using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using Cronograph.Shared;
using Microsoft.Extensions.Options;
using System.Reflection;

namespace Cronograph;

public static class Extensions
{
    public static IServiceCollection AddCronograph(this IServiceCollection services, IConfiguration configuration, CronographSettings? settings = default, Func<IConfiguration, ICronographStore>? storeFactory = null)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<Cronograph>();
        services.AddSingleton<ICronograph>(provider => provider.GetRequiredService<Cronograph>());
        services.AddHostedService(provider => provider.GetRequiredService<Cronograph>());
        services.AddOptions();
        if (settings == null)
        {
            settings = new CronographSettings { 
                MaxStoredJobRuns = configuration.GetValue<int?>($"Cronograph:{nameof(CronographSettings.MaxStoredJobRuns)}") ?? 10, 
                ShutdownTimeoutMs = configuration.GetValue<int?>($"Cronograph:{nameof(CronographSettings.ShutdownTimeoutMs)}") ?? 30000
            };
        }
        services.AddSingleton(Options.Create(settings));
        if (storeFactory != null)
            services.AddSingleton(_ => storeFactory(configuration));
        else
            services.TryAddSingleton<ICronographStore, InMemCronographStore>();
        services.AddSingleton<CronographMemoryCache>();
        return services;
    }
}
