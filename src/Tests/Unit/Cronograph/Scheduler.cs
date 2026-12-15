using Cronograph.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Cronograph.Tests.Unit.Cronograph;

/// <summary>A started Cronograph on a fake clock, with the store it was given.</summary>
public sealed class Scheduler : IAsyncDisposable
{
    readonly ServiceProvider provider;
    readonly IHostedService[] hosted;

    Scheduler(ServiceProvider provider)
    {
        this.provider = provider;
        hosted = provider.GetServices<IHostedService>().ToArray();
    }

    public FakeTimeProvider Clock => (FakeTimeProvider)provider.GetRequiredService<TimeProvider>();
    public ICronograph Cronograph => provider.GetRequiredService<ICronograph>();
    public ICronographStore Store => provider.GetRequiredService<ICronographStore>();

    public static async Task<Scheduler> Start(FakeTimeProvider clock, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCronograph(new ConfigurationBuilder().Build());
        configure?.Invoke(services);
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock));
        var scheduler = new Scheduler(services.BuildServiceProvider());
        foreach (var service in scheduler.hosted)
            await service.StartAsync(CancellationToken.None);
        return scheduler;
    }

    /// <summary>Moves the clock a second at a time, giving the scheduler a moment to act after each step.</summary>
    public async Task Advance(TimeSpan by)
    {
        for (var moved = TimeSpan.Zero; moved < by; moved += TimeSpan.FromSeconds(1))
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(15);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var service in hosted)
            await service.StopAsync(CancellationToken.None);
        await provider.DisposeAsync();
    }
}

/// <summary>A job action that records the clock's time each time it fires.</summary>
public sealed class Firings(TimeProvider clock)
{
    readonly List<DateTimeOffset> times = [];

    public IReadOnlyList<DateTimeOffset> Times { get { lock (times) return times.ToList(); } }

    /// <summary>The firing times, cut to whole seconds: the scheduler polls once a second, so a firing lands within the second it was due.</summary>
    public IReadOnlyList<DateTimeOffset> Seconds =>
        Times.Select(t => new DateTimeOffset(t.UtcTicks - t.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero)).ToList();

    public Task Fire(Microsoft.Extensions.Logging.ILogger _, CancellationToken __)
    {
        lock (times) times.Add(clock.GetUtcNow());
        return Task.CompletedTask;
    }
}
