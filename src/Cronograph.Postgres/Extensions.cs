using Cronograph.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Cronograph.Postgres;

public static class Extensions
{
    /// <summary>Makes Cronograph keep its jobs in Postgres, before or after <c>AddCronograph</c>.</summary>
    public static IServiceCollection AddCronographPostgres(this IServiceCollection services, string connectionString) =>
        services.AddCronographPostgres(NpgsqlDataSource.Create(connectionString));

    /// <summary>Makes Cronograph keep its jobs in Postgres, before or after <c>AddCronograph</c>.</summary>
    public static IServiceCollection AddCronographPostgres(this IServiceCollection services, NpgsqlDataSource dataSource)
    {
        services.RemoveAll<ICronographStore>();
        services.AddSingleton<ICronographStore>(provider =>
            new PostgresCronographStore(dataSource, provider.GetService<ILoggerFactory>()));
        return services;
    }
}
