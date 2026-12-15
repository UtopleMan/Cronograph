using Npgsql;
using Testcontainers.PostgreSql;

namespace Cronograph.Tests.Unit.Postgres;

/// <summary>One Postgres container for the test class; each test gets an empty database of its own.</summary>
public sealed class PostgresServer : IAsyncLifetime
{
    readonly PostgreSqlContainer container = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public async ValueTask InitializeAsync() => await container.StartAsync();

    public async ValueTask DisposeAsync() => await container.DisposeAsync();

    public async Task<NpgsqlDataSource> EmptyDatabase()
    {
        var name = "test_" + Guid.NewGuid().ToString("N");
        await using (var admin = NpgsqlDataSource.Create(container.GetConnectionString()))
            await admin.CreateCommand($"create database {name}").ExecuteNonQueryAsync();
        return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(container.GetConnectionString()) { Database = name }.ConnectionString);
    }

    /// <summary>The tables in the cronograph schema, by name.</summary>
    public static async Task<List<string>> CronographTables(NpgsqlDataSource database, CancellationToken cancellationToken)
    {
        var tables = new List<string>();
        await using var reader = await database
            .CreateCommand("select table_name from information_schema.tables where table_schema = 'cronograph' order by 1")
            .ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            tables.Add(reader.GetString(0));
        return tables;
    }
}
