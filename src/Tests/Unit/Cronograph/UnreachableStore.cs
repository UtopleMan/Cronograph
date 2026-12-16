using System.Collections.Concurrent;
using Cronograph.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cronograph.Tests.Unit.Cronograph;

/// <summary>
/// A store kept in memory that can be made unreachable, as a database is when it is down: while it is, every call
/// throws, starting its lock included. It counts the looks for due jobs, and a job run stored once Cronograph stops is
/// cancelled.
/// </summary>
public sealed class UnreachableStore : ICronographStore, ICronographLock
{
    readonly ConcurrentDictionary<string, Job> jobs = new();
    int looks;

    public bool IsUnreachable { get; set; }

    /// <summary>How many times Cronograph has looked for due jobs, reached or not.</summary>
    public int Looks => Volatile.Read(ref looks);

    void ThrowIfUnreachable()
    {
        if (IsUnreachable)
            throw new InvalidOperationException("The store can't be reached.");
    }

    public Task UpsertJob(Job job, CancellationToken cancellationToken)
    {
        ThrowIfUnreachable();
        jobs[job.Name] = job;
        return Task.CompletedTask;
    }

    public Task<Job?> GetJob(string jobName, CancellationToken cancellationToken)
    {
        ThrowIfUnreachable();
        return Task.FromResult(jobs.GetValueOrDefault(jobName));
    }

    public Task<IEnumerable<Job>> GetJobs(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref looks);
        ThrowIfUnreachable();
        return Task.FromResult<IEnumerable<Job>>(jobs.Values.ToList());
    }

    public Task RemoveJob(string jobName, CancellationToken cancellationToken)
    {
        ThrowIfUnreachable();
        jobs.TryRemove(jobName, out _);
        return Task.CompletedTask;
    }

    public Task Initialize(CancellationToken cancellationToken)
    {
        ThrowIfUnreachable();
        return Task.CompletedTask;
    }

    public Task<bool> TryLock(Job job, CancellationToken cancellationToken)
    {
        ThrowIfUnreachable();
        return Task.FromResult(true);
    }

    public Task Unlock(Job job) => Task.CompletedTask;

    public ICronographLock GetLock() => this;

    public ILogger GetLogger(JobRun jobRun) => NullLogger.Instance;

    // Cancelled as a database call is, so a job stopped mid-run ends cancelled.
    public Task UpsertJobRun(JobRun jobRun, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

    public Task AddLog(LogLine logLine) => Task.CompletedTask;

    public Task<IEnumerable<LogLine>> GetLog(string jobRunId, int skip = 0, int take = 100, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<LogLine>());

    public Task<IEnumerable<JobRun>> GetJobRuns(Job job, CancellationToken cancellationToken) =>
        Task.FromResult(Enumerable.Empty<JobRun>());
}
