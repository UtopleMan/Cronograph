using Cronograph.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Cronograph.Tests.Unit.Cronograph;

public class CronographTests
{
    static DateTimeOffset At(int year, int month, int day, int hour, int minute, int second) =>
        new(year, month, day, hour, minute, second, TimeSpan.Zero);

    static readonly DateTimeOffset Monday = new(2026, 1, 5, 12, 0, 0, 500, TimeSpan.Zero);

    [Fact]
    public async Task Jobs_fire_as_a_fake_time_provider_advances()
    {
        var clock = new FakeTimeProvider(Monday);
        await using var scheduler = await Scheduler.Start(clock);
        var firings = new Firings(clock);
        await scheduler.Cronograph.AddJob("every-ten-seconds", firings.Fire, "*/10 * * * * *", cancellationToken: TestContext.Current.CancellationToken);

        await scheduler.Advance(TimeSpan.FromSeconds(25));

        Assert.Equal([At(2026, 1, 5, 12, 0, 10), At(2026, 1, 5, 12, 0, 20)], firings.Seconds);
    }

    [Fact]
    public async Task A_replaced_job_fires_on_its_new_cron_and_time_zone()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 5, 6, 59, 58, TimeSpan.Zero));
        await using var scheduler = await Scheduler.Start(clock);
        var old = new Firings(clock);
        var replaced = new Firings(clock);
        var copenhagen = TimeZoneInfo.FindSystemTimeZoneById("Europe/Copenhagen");
        await scheduler.Cronograph.AddJob("morning", old.Fire, "0 9 * * *", cancellationToken: TestContext.Current.CancellationToken);

        await scheduler.Cronograph.AddJob("morning", replaced.Fire, "0 8 * * *", copenhagen, cancellationToken: TestContext.Current.CancellationToken);
        await scheduler.Advance(TimeSpan.FromSeconds(5));

        Assert.Empty(old.Times);
        Assert.Equal([At(2026, 1, 5, 7, 0, 0)], replaced.Seconds);
    }

    [Fact]
    public async Task A_removed_job_never_fires_again()
    {
        var clock = new FakeTimeProvider(Monday);
        await using var scheduler = await Scheduler.Start(clock);
        var firings = new Firings(clock);
        await scheduler.Cronograph.AddJob("every-ten-seconds", firings.Fire, "*/10 * * * * *", cancellationToken: TestContext.Current.CancellationToken);
        await scheduler.Advance(TimeSpan.FromSeconds(12));

        await scheduler.Cronograph.RemoveJob("every-ten-seconds", TestContext.Current.CancellationToken);
        await scheduler.Advance(TimeSpan.FromSeconds(30));

        Assert.Single(firings.Times);
        Assert.Null(await scheduler.Store.GetJob("every-ten-seconds", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task After_downtime_a_job_fires_once_for_the_newest_missed_time()
    {
        var clock = new FakeTimeProvider(Monday);
        var ct = TestContext.Current.CancellationToken;
        ICronographStore store;
        await using (var before = await Scheduler.Start(clock))
        {
            await before.Cronograph.AddJob("every-ten-seconds", (_, _) => Task.CompletedTask, "*/10 * * * * *", cancellationToken: ct);
            store = before.Store;
        }
        clock.Advance(TimeSpan.FromMinutes(1));
        var firings = new Firings(clock);

        await using var after = await Scheduler.Start(clock, services => services.AddSingleton(store));
        await after.Cronograph.AddJob("every-ten-seconds", firings.Fire, "*/10 * * * * *", cancellationToken: ct);
        await after.Advance(TimeSpan.FromSeconds(3));

        Assert.Single(firings.Times);
        Assert.Equal(At(2026, 1, 5, 12, 1, 10), (await store.GetJob("every-ten-seconds", ct))!.NextJobRunTime);
    }
}
