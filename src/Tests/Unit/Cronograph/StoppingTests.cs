using Cronograph.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Cronograph.Tests.Unit.Cronograph;

/// <summary>Cronograph stopping while a job runs, as when the host shuts down.</summary>
public class StoppingTests
{
    static readonly DateTimeOffset Monday = new(2026, 1, 5, 12, 0, 0, 500, TimeSpan.Zero);

    [Fact]
    public async Task Stopping_while_a_job_runs_ends_quietly_when_the_job_ends_cancelled()
    {
        var clock = new FakeTimeProvider(Monday);
        var running = new TaskCompletionSource();
        var scheduler = await Scheduler.Start(clock, services => services.AddSingleton<ICronographStore>(new UnreachableStore()));
        var cronograph = (BackgroundService)scheduler.Cronograph;
        await scheduler.Cronograph.AddJob(
            "waits-for-the-stop",
            async (_, ct) =>
            {
                running.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
            },
            "*/10 * * * * *",
            cancellationToken: TestContext.Current.CancellationToken);
        // The step that fires the job isn't waited on, as the job runs until the stop.
        await scheduler.Advance(TimeSpan.FromSeconds(9));
        scheduler.Clock.Advance(TimeSpan.FromSeconds(1));
        await running.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await scheduler.DisposeAsync();

        Assert.Null(cronograph.ExecuteTask?.Exception);
    }
}
