using Cronos;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Cronograph.Shared;
using Microsoft.Extensions.Options;

namespace Cronograph;
public class Cronograph : BackgroundService, ICronograph
{
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private readonly TimeProvider timeProvider;
    private readonly ICronographStore store;
    private readonly ILogger<Cronograph> logger;
    private readonly CronographMemoryCache cache;
    private readonly IOptions<CronographSettings> settings;
    private readonly IServiceProvider provider;
    List<JobTask> runningTasks = [];
    // Serialises this instance's reads and writes of a job's stored row, so a firing and an upsert never undo each other.
    readonly SemaphoreSlim gate = new(1, 1);
    // Changes the store couldn't take when made, by job name; null removes the job. Guarded by the gate.
    readonly Dictionary<string, Job?> pending = [];

    public Cronograph(TimeProvider timeProvider, ICronographStore store, IServiceProvider provider, ILogger<Cronograph> logger,
        CronographMemoryCache cache, IOptions<CronographSettings> settings)
    {
        this.timeProvider = timeProvider;
        this.store = store;
        this.logger = logger;
        this.cache = cache;
        this.provider = provider;
        this.settings = settings;
    }
    DateTimeOffset UtcNow => timeProvider.GetUtcNow();
    public async Task AddJob(string name, Func<ILogger, CancellationToken, Task> call, string cron, TimeZoneInfo? timeZone = default, 
        bool isSingleton = false, CancellationToken cancellationToken = default)
    {
        var jobFunction = CreateJobFunction(name, call, cron.ToCron());
        await Upsert(CreateJob(name, "job()", cron, timeZone, isSingleton), jobFunction, cancellationToken);
    }
    public async Task AddJob(string name, Func<ILogger, CancellationToken, Task> call, TimeSpan timeSpan, TimeZoneInfo? timeZone = null, 
        bool isSingleton = false, CancellationToken cancellationToken = default)
    {
        var jobFunction = CreateJobFunction(name, call, timeSpan);
        await Upsert(CreateJob(name, "job()", timeSpan, timeZone, isSingleton), jobFunction, cancellationToken);
    }
    public async Task AddOneShot(string name, Func<ILogger, CancellationToken, Task> call, string cron, TimeZoneInfo? timeZone = default, 
        bool isSingleton = false, CancellationToken cancellationToken = default)
    {
        var jobFunction = CreateJobFunction(name, call, cron.ToCron());
        await Upsert(CreateJob(name, "oneshot()", cron, timeZone, isSingleton) with { OneShot = true }, jobFunction, cancellationToken);
    }
    public async Task AddScheduledService<T>(string name, string cron, TimeZoneInfo? timeZone = default, bool isSingleton = false, 
        CancellationToken cancellationToken = default) where T : IScheduledService
    {
        var service = provider.GetRequiredService<T>();
        var jobFunction = CreateJobFunction(name, (logger, cancellationToken) => service.ExecuteAsync(logger, cancellationToken), cron.ToCron());
        await Upsert(CreateJob(name, service.GetType().FullName!, cron, timeZone, isSingleton), jobFunction, cancellationToken);
    }
    public async Task AddScheduledService<T>(string name, TimeSpan timeSpan, TimeZoneInfo? timeZone = default, bool isSingleton = false, 
        CancellationToken cancellationToken = default) where T : IScheduledService
    {
        var service = provider.GetRequiredService<T>();
        var jobFunction = CreateJobFunction(name, (logger, cancellationToken) => service.ExecuteAsync(logger, cancellationToken), timeSpan);
        await Upsert(CreateJob(name, service.GetType().FullName!, timeSpan, timeZone, isSingleton), jobFunction, cancellationToken);
    }
    /// <summary>
    /// Stores the job, keeping its stored next time while its timing is unchanged, so a time missed while the app was
    /// down still fires; a new job, or one whose timing changed, gets its next time from now. Last-run details are kept.
    /// </summary>
    async Task Upsert(Job job, JobFunction jobFunction, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            cache.UpsertJobFunction(jobFunction);
            await Store(job.Name, job, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }
    /// <summary>
    /// Stores a job, or removes it when null. A store that can't be reached keeps the change in memory, and the loop
    /// stores it once the store is reached again, the newest change to a job winning.
    /// </summary>
    async Task Store(string name, Job? job, CancellationToken cancellationToken)
    {
        pending[name] = job;
        try
        {
            await Apply(name, job, cancellationToken);
            pending.Remove(name);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Job {name} can't be stored now; it is stored once the store is reached again", name);
        }
    }
    async Task Apply(string name, Job? job, CancellationToken cancellationToken)
    {
        if (job == null)
            await store.RemoveJob(name, cancellationToken);
        else
            await store.UpsertJob(await Replacing(job, cancellationToken), cancellationToken);
    }
    /// <summary>Stores the changes the store couldn't take when they were made; throws while it still can't.</summary>
    async Task StorePending(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            foreach (var (name, job) in pending.ToList())
            {
                await Apply(name, job, cancellationToken);
                pending.Remove(name);
            }
        }
        finally
        {
            gate.Release();
        }
    }
    async Task<Job> Replacing(Job job, CancellationToken cancellationToken)
    {
        var stored = await store.GetJob(job.Name, cancellationToken);
        if (stored == null)
            return job with { NextJobRunTime = GetNextOccurrence(job) };
        var sameTiming = stored.TimingType == job.TimingType && stored.CronString == job.CronString &&
            stored.TimeSpan == job.TimeSpan && stored.TimeZoneId == job.TimeZoneId && stored.OneShot == job.OneShot;
        return job with
        {
            NextJobRunTime = sameTiming ? stored.NextJobRunTime : GetNextOccurrence(job),
            State = stored.State == JobStates.Stopped && sameTiming ? JobStates.Stopped : JobStates.Waiting,
            LastJobRunState = stored.LastJobRunState,
            LastJobRunMessage = stored.LastJobRunMessage,
            LastJobRunTime = stored.LastJobRunTime
        };
    }
    public async Task RemoveJob(string name, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            cache.RemoveJobFunction(name);
            await Store(name, null, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }
    private DateTimeOffset GetNextOccurrence(Job job)
    {
        if (job.TimingType == TimingTypes.Cron)
        {
            var timeZoneInfo = TimeZoneInfo.FindSystemTimeZoneById(job.TimeZoneId);
            return job.CronString.ToCron().GetNextOccurrence(UtcNow, timeZoneInfo) ?? DateTimeOffset.MinValue;
        }
        else
            return UtcNow.Add(job.TimeSpan);
    }
    Job CreateJob(string name, string className, string cron, TimeZoneInfo? timeZone, bool isSingleton)
    {
        var usedTimeZone = timeZone;
        if (usedTimeZone == default)
            usedTimeZone = TimeZoneInfo.Utc;

        return new Job(name, className, TimingTypes.Cron, cron, TimeSpan.Zero, usedTimeZone.Id, isSingleton);
    }
    Job CreateJob(string name, string className, TimeSpan timeSpan, TimeZoneInfo? timeZone, bool isSingleton)
    {
        var usedTimeZone = timeZone;
        if (usedTimeZone == default)
            usedTimeZone = TimeZoneInfo.Utc;

        return new Job(name, className, TimingTypes.TimeSpan, String.Empty, timeSpan, usedTimeZone.Id, isSingleton);
    }
    JobFunction CreateJobFunction(string jobName, Func<ILogger, CancellationToken, Task> call, CronExpression cronExpression) => 
        new JobFunction(jobName, call, TimingTypes.Cron, cronExpression, TimeSpan.Zero);
    JobFunction CreateJobFunction(string jobName, Func<ILogger, CancellationToken, Task> call, TimeSpan timeSpan) =>
        new JobFunction(jobName, call, TimingTypes.Cron, null, timeSpan);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        CancellationTokenSource cancellationTokenSource = new();

        // A store that can't be reached as the app starts is started on a later tick, rather than ending the loop.
        var started = false;
        var failing = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!started)
                {
                    await store.GetLock().Initialize(stoppingToken);
                    started = true;
                }
                await StorePending(stoppingToken);
                var jobs = await GetJobsReadyToRun(stoppingToken);
                if (failing)
                {
                    logger.LogInformation("Cronograph reaches its store again");
                    failing = false;
                }
                if (jobs == null || !jobs.Any())
                {
                    await Task.Delay(PollInterval, timeProvider, stoppingToken);
                    continue;
                }
                logger.LogTrace("Job(s) that are ready to run are [{jobs}]", GetJobs(jobs));

                if (stoppingToken.IsCancellationRequested)
                    return;
                foreach (var job in jobs)
                    await ExecuteJob(job, cancellationTokenSource.Token);
                
                var allJobs = await store.GetJobs(stoppingToken);
                logger.LogTrace("Current job states are [{allJobs}]", GetJobsAndState(allJobs));
                await Task.Delay(PollInterval, timeProvider, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                // Told once per outage, not every second.
                if (!failing)
                    logger.LogWarning(exception, "Error caught in Cronograph.ExecuteAsync(). Trying again every second");
                else
                    logger.LogDebug(exception, "Error caught in Cronograph.ExecuteAsync(). Trying again in a second");
                failing = true;
                await WaitATick(stoppingToken);
            }
        }
        logger.LogTrace("Cronograph is shutting down..");
        await StopRunningTasks(cancellationTokenSource);
        logger.LogTrace("Cronograph is done");
    }

    // A failed start or look is tried again a tick later, never at once, so a store that can't be reached isn't hammered.
    async Task WaitATick(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(PollInterval, timeProvider, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    // Jobs get until the shutdown timeout to end; one that ends cancelled or failed doesn't fail the stop. Every singleton
    // job's lock is let go, as one cancelled before it ran never let go of its own.
    private async Task StopRunningTasks(CancellationTokenSource cancellationTokenSource)
    {
        cancellationTokenSource.Cancel();
        CleanUpFinishedTasks();

        if (runningTasks.Any())
            logger.LogInformation("Waiting for jobs to finish before shutting down..");
        var allEnded = Task.WhenAll(runningTasks.Select(x => x.Task));
        await Task.WhenAny(allEnded, Task.Delay(settings.Value.ShutdownTimeoutMs));
        if (allEnded.IsFaulted)
            logger.LogDebug(allEnded.Exception, "Jobs failed while Cronograph stopped");

        foreach (var stillRunningTask in runningTasks)
        {
            if (stillRunningTask.Job.IsSingleton)
            {
                var jobLock = store.GetLock();
                await jobLock.Unlock(stillRunningTask.Job);
            }
        }
    }

    string GetJobsAndState(IEnumerable<Job> jobs)
    {
        if (jobs == null || !jobs.Any())
            return "";
        return jobs.Select(x => x.Name + ":" + x.State).Aggregate((c, n) => c + ", " + n);
    }

    string GetJobs(IEnumerable<Job>? jobs)
    {
        if (jobs == null || !jobs.Any())
            return "";
        return jobs.Select(x => x.Name).Aggregate((c, n) => c + ", " + n);
    }

    async Task ExecuteJob(Job job, CancellationToken stoppingToken)
    {
        ICronographLock jobLock = new AlwaysAllowCronographLock();
        if (job.IsSingleton)
            jobLock = store.GetLock();

        if (!(await jobLock.TryLock(job, stoppingToken)))
        {
            logger.LogTrace("Job {name} not allowed to run", job.Name);
            return;
        }
        logger.LogTrace("Job {name} locked", job.Name);

        var started = await Start(job.Name, stoppingToken);
        if (started == null)
        {
            await jobLock.Unlock(job);
            logger.LogTrace("Job {name} no longer due", job.Name);
            return;
        }
        job = started;
#pragma warning disable CS4014
        var task = Task.Run(
            async () =>
            {
                try
                {
                    await RunAction(job, stoppingToken);
                }
                finally 
                {
                    await jobLock.Unlock(job);
                    logger.LogTrace("Job {name} released", job.Name);
                }
            },
            stoppingToken);
        AddRunningTask(job, task);
#pragma warning restore CS4014
        logger.LogInformation("Started job [{job}]", job.Name);
    }
    /// <summary>
    /// Marks the job running and moves its next time on, reading it afresh after the lock is taken: another host may
    /// have fired it, or it may have been replaced or removed, since it was found due. Null when it is no longer due.
    /// </summary>
    async Task<Job?> Start(string name, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var job = await store.GetJob(name, cancellationToken);
            if (job == null || !IsDue(job))
                return null;
            job = job with
            {
                State = JobStates.Running,
                NextJobRunTime = job.OneShot ? DateTimeOffset.MinValue : GetNextOccurrence(job)
            };
            await store.UpsertJob(job, cancellationToken);
            return job;
        }
        finally
        {
            gate.Release();
        }
    }
    bool IsDue(Job job) =>
        cache.GetJobFunction(job.Name) != null &&
        (job.State == JobStates.Finished || job.State == JobStates.Waiting) &&
        job.NextJobRunTime != DateTimeOffset.MinValue &&
        job.NextJobRunTime <= UtcNow;
    private void AddRunningTask(Job job, Task task)
    {
        runningTasks.Add(new JobTask(job, task));
        CleanUpFinishedTasks();
    }

    private void CleanUpFinishedTasks()
    {
        foreach (var stoppedTask in runningTasks.Where(x => x.Task.IsCompleted || x.Task.IsCanceled || x.Task.IsFaulted || x.Task.IsCompletedSuccessfully).ToList())
            runningTasks.Remove(stoppedTask);

    }

    async Task RunAction(Job job, CancellationToken stoppingToken)
    {
        var start = UtcNow;
        var run = new JobRun(GetId(), job.Name, JobRunStates.Running, start);
        await store.UpsertJobRun(run, stoppingToken);

        var jobFunction = cache.GetJobFunction(job.Name);
        if (jobFunction == null)
            return;
        try
        {
            var logger = store.GetLogger(run);

            await jobFunction.Action(logger, stoppingToken);
            var end = UtcNow;
            await Finish(job.Name, JobRunStates.Success, "", end, stoppingToken);

            run = run with { State = JobRunStates.Success, End = end };
            await store.UpsertJobRun(run, stoppingToken);
        }
        catch (Exception exception)
        {
            var errorMessage = $"Error caught in job [{job.Name}] - {exception.Message}";
            logger.LogError(exception, errorMessage);

            var end = UtcNow;
            run = run with { State = JobRunStates.Failed, End = end, ErrorMessage = errorMessage, ExceptionDetails = exception.ToString() };
            await store.UpsertJobRun(run, stoppingToken);

            await Finish(job.Name, JobRunStates.Failed, errorMessage, end, stoppingToken);
        }
    }
    /// <summary>Records how a run ended on the job as stored now, so a replacement made while it ran is kept and a removed job stays removed.</summary>
    async Task Finish(string name, JobRunStates state, string message, DateTimeOffset end, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            var job = await store.GetJob(name, CancellationToken.None);
            if (job == null || cache.GetJobFunction(name) == null)
                return;
            await store.UpsertJob(job with
            {
                State = job.OneShot ? JobStates.Stopped : job.State == JobStates.Running ? JobStates.Finished : job.State,
                LastJobRunState = state,
                LastJobRunMessage = message,
                LastJobRunTime = end
            }, CancellationToken.None);
        }
        finally
        {
            gate.Release();
        }
    }
    string GetId()
    {
        return GlobalId.Next();
    }
    async Task<IEnumerable<Job>> GetJobsReadyToRun(CancellationToken cancellationToken)
    {
        var jobs = await store.GetJobs(cancellationToken);
        return jobs.Where(IsDue).ToList();
    }
}
