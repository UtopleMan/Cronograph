using Cronograph.Postgres;
using Cronograph.Tests.Unit.Cronograph;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Cronograph.Tests.Unit.Postgres;

/// <summary>Cronograph running on the Postgres store, as hosts sharing one database would.</summary>
public class PostgresSchedulingTests(PostgresServer server) : IClassFixture<PostgresServer>
{
    static readonly DateTimeOffset Monday = new(2026, 1, 5, 12, 0, 0, 500, TimeSpan.Zero);
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static Task<Scheduler> Host(FakeTimeProvider clock, NpgsqlDataSource database) =>
        Scheduler.Start(clock, services => services.AddCronographPostgres(database));

    static DateTimeOffset Second(DateTimeOffset time) => new(time.UtcTicks - time.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

    [Fact]
    public async Task Next_and_last_fire_times_survive_a_restart()
    {
        await using var database = await server.EmptyDatabase();
        var clock = new FakeTimeProvider(Monday);
        await using (var before = await Host(clock, database))
        {
            await before.Cronograph.AddJob("every-ten-seconds", (_, _) => Task.CompletedTask, "*/10 * * * * *", cancellationToken: Ct);
            await before.Advance(TimeSpan.FromSeconds(12));
        }

        await using var after = await Host(clock, database);
        await after.Cronograph.AddJob("every-ten-seconds", (_, _) => Task.CompletedTask, "*/10 * * * * *", cancellationToken: Ct);

        var job = await after.Store.GetJob("every-ten-seconds", Ct);
        Assert.Equal(new DateTimeOffset(2026, 1, 5, 12, 0, 10, TimeSpan.Zero), Second(job!.LastJobRunTime));
        Assert.Equal(new DateTimeOffset(2026, 1, 5, 12, 0, 20, TimeSpan.Zero), job.NextJobRunTime);
    }

    [Fact]
    public async Task A_job_locked_by_one_host_does_not_fire_on_another()
    {
        await using var database = await server.EmptyDatabase();
        var clock = new FakeTimeProvider(Monday);
        await using var one = await Host(clock, database);
        await using var other = await Host(clock, database);
        var firings = new Firings(clock);
        await other.Cronograph.AddJob("every-ten-seconds", firings.Fire, "*/10 * * * * *", isSingleton: true, cancellationToken: Ct);
        var job = (await other.Store.GetJob("every-ten-seconds", Ct))!;
        var oneLock = one.Store.GetLock();
        Assert.True(await oneLock.TryLock(job, Ct));

        await other.Advance(TimeSpan.FromSeconds(12));
        var whileLocked = firings.Times.Count;
        await oneLock.Unlock(job);
        await other.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(0, whileLocked);
        Assert.Single(firings.Times);
    }

    [Fact]
    public async Task No_job_run_history_is_stored()
    {
        await using var database = await server.EmptyDatabase();
        var clock = new FakeTimeProvider(Monday);
        await using var host = await Host(clock, database);
        await host.Cronograph.AddJob("succeeds", (_, _) => Task.CompletedTask, "*/10 * * * * *", cancellationToken: Ct);
        await host.Cronograph.AddJob("fails", (_, _) => throw new InvalidOperationException("boom"), "*/10 * * * * *", cancellationToken: Ct);

        await host.Advance(TimeSpan.FromSeconds(25));

        var job = (await host.Store.GetJob("succeeds", Ct))!;
        Assert.Empty(await host.Store.GetJobRuns(job, Ct));
        Assert.Equal(["job"], await PostgresServer.CronographTables(database, Ct));
        Assert.Equal(2L, await database.CreateCommand("select count(*) from cronograph.job").ExecuteScalarAsync(Ct));
    }
}
