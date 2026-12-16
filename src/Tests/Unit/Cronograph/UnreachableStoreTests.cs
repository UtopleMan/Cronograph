using Cronograph.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Cronograph.Tests.Unit.Cronograph;

/// <summary>Cronograph riding out a store it can't reach, as when the database is down.</summary>
public class UnreachableStoreTests
{
    static readonly DateTimeOffset Monday = new(2026, 1, 5, 12, 0, 0, 500, TimeSpan.Zero);

    static Task<Scheduler> StartWith(UnreachableStore store, FakeTimeProvider clock) =>
        Scheduler.Start(clock, services => services.AddSingleton<ICronographStore>(store));

    [Fact]
    public async Task A_store_that_fails_to_start_is_started_again_and_its_jobs_fire_once_it_is_reached()
    {
        var clock = new FakeTimeProvider(Monday);
        var store = new UnreachableStore { IsUnreachable = true };
        var firings = new Firings(clock);
        await using var scheduler = await StartWith(store, clock);
        await scheduler.Advance(TimeSpan.FromSeconds(3));

        store.IsUnreachable = false;
        await scheduler.Cronograph.AddJob("every-ten-seconds", firings.Fire, "*/10 * * * * *", cancellationToken: TestContext.Current.CancellationToken);
        await scheduler.Advance(TimeSpan.FromSeconds(15));

        Assert.NotEmpty(firings.Times);
    }

    [Fact]
    public async Task A_failed_look_for_due_jobs_waits_a_second_before_looking_again()
    {
        var clock = new FakeTimeProvider(Monday);
        var store = new UnreachableStore();
        await using var scheduler = await StartWith(store, clock);
        await scheduler.Advance(TimeSpan.FromSeconds(1));
        store.IsUnreachable = true;
        var before = store.Looks;

        await scheduler.Advance(TimeSpan.FromSeconds(3));

        Assert.InRange(store.Looks - before, 1, 4);
    }

    [Fact]
    public async Task A_job_added_while_the_store_is_unreachable_is_stored_and_fires_once_it_is_reached()
    {
        var clock = new FakeTimeProvider(Monday);
        var store = new UnreachableStore { IsUnreachable = true };
        var firings = new Firings(clock);
        await using var scheduler = await StartWith(store, clock);
        await scheduler.Cronograph.AddJob("every-ten-seconds", firings.Fire, "*/10 * * * * *", cancellationToken: TestContext.Current.CancellationToken);

        store.IsUnreachable = false;
        await scheduler.Advance(TimeSpan.FromSeconds(15));

        Assert.NotNull(await store.GetJob("every-ten-seconds", TestContext.Current.CancellationToken));
        Assert.NotEmpty(firings.Times);
    }

    [Fact]
    public async Task A_job_removed_while_the_store_is_unreachable_is_removed_once_it_is_reached()
    {
        var clock = new FakeTimeProvider(Monday);
        var store = new UnreachableStore();
        var firings = new Firings(clock);
        await using var scheduler = await StartWith(store, clock);
        await scheduler.Cronograph.AddJob("every-ten-seconds", firings.Fire, "*/10 * * * * *", cancellationToken: TestContext.Current.CancellationToken);
        store.IsUnreachable = true;
        await scheduler.Cronograph.RemoveJob("every-ten-seconds", TestContext.Current.CancellationToken);

        store.IsUnreachable = false;
        await scheduler.Advance(TimeSpan.FromSeconds(3));

        Assert.Null(await store.GetJob("every-ten-seconds", TestContext.Current.CancellationToken));
    }
}
