using Cronograph.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Cronograph.Tests.Unit.Cronograph;

/// <summary>A started Cronograph on a fake clock, with the store it was given.</summary>
public sealed class Scheduler : IAsyncDisposable
{
    static readonly TimeSpan SettleTimeout = TimeSpan.FromSeconds(30);

    readonly ServiceProvider provider;
    readonly IHostedService[] hosted;
    readonly Activity activity;
    readonly WatchedClock watchedClock;
    readonly WatchedStore watchedStore;

    Scheduler(ServiceProvider provider, Activity activity, WatchedClock watchedClock)
    {
        this.provider = provider;
        this.activity = activity;
        this.watchedClock = watchedClock;
        hosted = provider.GetServices<IHostedService>().ToArray();
        watchedStore = (WatchedStore)provider.GetRequiredService<ICronographStore>();
    }

    public FakeTimeProvider Clock => watchedClock.Fake;
    public ICronograph Cronograph => provider.GetRequiredService<ICronograph>();
    public ICronographStore Store => watchedStore;

    public static async Task<Scheduler> Start(FakeTimeProvider clock, Action<IServiceCollection>? configure = null)
    {
        var activity = new Activity();
        var watchedClock = new WatchedClock(clock, activity);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCronograph(new ConfigurationBuilder().Build());
        configure?.Invoke(services);
        services.Replace(ServiceDescriptor.Singleton<TimeProvider>(watchedClock));
        var store = services.Last(d => d.ServiceType == typeof(ICronographStore));
        services.RemoveAll<ICronographStore>();
        services.AddSingleton<ICronographStore>(p => new WatchedStore(Create(p, store), activity));
        var scheduler = new Scheduler(services.BuildServiceProvider(), activity, watchedClock);
        foreach (var service in scheduler.hosted)
            await service.StartAsync(CancellationToken.None);
        return scheduler;
    }

    static ICronographStore Create(IServiceProvider provider, ServiceDescriptor descriptor) =>
        (ICronographStore)(descriptor.ImplementationInstance
            ?? descriptor.ImplementationFactory?.Invoke(provider)
            ?? ActivatorUtilities.CreateInstance(provider, descriptor.ImplementationType!));

    /// <summary>
    /// Moves the clock a second at a time. Before and after each step it waits until the scheduler has settled: its
    /// loop is waiting on the clock again and every job it started has ended, so no step goes by unseen.
    /// </summary>
    public async Task Advance(TimeSpan by)
    {
        for (var moved = TimeSpan.Zero; moved < by; moved += TimeSpan.FromSeconds(1))
        {
            await Settled();
            Clock.Advance(TimeSpan.FromSeconds(1));
        }
        await Settled();
    }

    async Task Settled()
    {
        while (true)
        {
            var change = activity.Next;
            if (watchedClock.IsWaiting && watchedStore.NoneRunning)
                return;
            try
            {
                await change.WaitAsync(SettleTimeout);
            }
            catch (TimeoutException)
            {
                throw new TimeoutException(
                    $"Cronograph didn't settle within {SettleTimeout}: waiting on the clock {watchedClock.IsWaiting}, jobs running {!watchedStore.NoneRunning}");
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var service in hosted)
            await service.StopAsync(CancellationToken.None);
        await provider.DisposeAsync();
    }
}

/// <summary>Tells whoever waits that something the scheduler does has changed.</summary>
sealed class Activity
{
    TaskCompletionSource next = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Next => Volatile.Read(ref next).Task;

    public void Changed() =>
        Interlocked.Exchange(ref next, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
}

/// <summary>The fake clock as Cronograph sees it, knowing whether something waits on it: Cronograph's loop, between looks.</summary>
sealed class WatchedClock(FakeTimeProvider fake, Activity activity) : TimeProvider
{
    int waiting;

    public FakeTimeProvider Fake => fake;
    void Changed() => activity.Changed();
    public bool IsWaiting => Volatile.Read(ref waiting) > 0;

    public override DateTimeOffset GetUtcNow() => fake.GetUtcNow();
    public override long GetTimestamp() => fake.GetTimestamp();
    public override long TimestampFrequency => fake.TimestampFrequency;
    public override TimeZoneInfo LocalTimeZone => fake.LocalTimeZone;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Interlocked.Increment(ref waiting);
        var timer = new Timer(this);
        timer.Inner = fake.CreateTimer(s => { timer.Ended(); callback(s); }, state, dueTime, period);
        activity.Changed();
        return timer;
    }

    sealed class Timer(WatchedClock clock) : ITimer
    {
        int ended;
        public ITimer? Inner { get; set; }

        // A timer stops being waited on when it fires or is disposed, whichever comes first.
        public void Ended()
        {
            if (Interlocked.Exchange(ref ended, 1) == 1)
                return;
            Interlocked.Decrement(ref clock.waiting);
            clock.Changed();
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => Inner!.Change(dueTime, period);

        public void Dispose()
        {
            Ended();
            Inner?.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A store that knows which jobs Cronograph has marked running and not yet marked otherwise or removed.</summary>
sealed class WatchedStore(ICronographStore inner, Activity activity) : ICronographStore
{
    readonly HashSet<string> running = [];

    public bool NoneRunning { get { lock (running) return running.Count == 0; } }

    public async Task UpsertJob(Job job, CancellationToken cancellationToken)
    {
        await inner.UpsertJob(job, cancellationToken);
        lock (running)
        {
            if (job.State == JobStates.Running)
                running.Add(job.Name);
            else
                running.Remove(job.Name);
        }
        activity.Changed();
    }

    public async Task RemoveJob(string jobName, CancellationToken cancellationToken)
    {
        await inner.RemoveJob(jobName, cancellationToken);
        lock (running)
            running.Remove(jobName);
        activity.Changed();
    }

    public Task UpsertJobRun(JobRun jobRun, CancellationToken cancellationToken) => inner.UpsertJobRun(jobRun, cancellationToken);
    public Task AddLog(LogLine logLine) => inner.AddLog(logLine);
    public Task<IEnumerable<LogLine>> GetLog(string jobRunId, int skip = 0, int take = 100, CancellationToken cancellationToken = default) =>
        inner.GetLog(jobRunId, skip, take, cancellationToken);
    public Task<Job?> GetJob(string jobName, CancellationToken cancellationToken) => inner.GetJob(jobName, cancellationToken);
    public Task<IEnumerable<Job>> GetJobs(CancellationToken cancellationToken) => inner.GetJobs(cancellationToken);
    public Task<IEnumerable<JobRun>> GetJobRuns(Job job, CancellationToken cancellationToken) => inner.GetJobRuns(job, cancellationToken);
    public ICronographLock GetLock() => inner.GetLock();
    public ILogger GetLogger(JobRun jobRun) => inner.GetLogger(jobRun);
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
