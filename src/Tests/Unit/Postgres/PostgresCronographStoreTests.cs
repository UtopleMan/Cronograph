using Cronograph.Postgres;
using Cronograph.Shared;

namespace Cronograph.Tests.Unit.Postgres;

public class PostgresCronographStoreTests(PostgresServer server) : IClassFixture<PostgresServer>
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Creates_its_cronograph_schema_on_an_empty_database()
    {
        await using var database = await server.EmptyDatabase();

        await new PostgresCronographStore(database).Initialize(Ct);

        Assert.Equal(["job"], await PostgresServer.CronographTables(database, Ct));
    }

    [Fact]
    public async Task Creates_its_cronograph_schema_on_an_existing_database_and_keeps_what_is_there()
    {
        await using var database = await server.EmptyDatabase();
        await database.CreateCommand("create table public.app_table (id int)").ExecuteNonQueryAsync(Ct);
        var before = new PostgresCronographStore(database);
        await before.Initialize(Ct);
        await before.UpsertJob(Job("nightly"), Ct);

        var after = new PostgresCronographStore(database);
        await after.Initialize(Ct);

        Assert.Equal(["job"], await PostgresServer.CronographTables(database, Ct));
        Assert.Equal(Job("nightly"), await after.GetJob("nightly", Ct));
    }

    static Job Job(string name) =>
        new Job(name, "job()", TimingTypes.Cron, "0 3 * * *", TimeSpan.Zero, "Europe/Copenhagen", isSingleton: true) with
        {
            NextJobRunTime = new DateTimeOffset(2026, 1, 6, 2, 0, 0, TimeSpan.Zero)
        };
}
