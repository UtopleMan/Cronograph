using Cronograph.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Cronograph.Postgres;

/// <summary>
/// Keeps jobs with their next and last fire times in the <c>cronograph</c> schema, which it creates itself.
/// It keeps no run history and no log lines.
/// </summary>
public sealed class PostgresCronographStore(NpgsqlDataSource dataSource, ILoggerFactory? loggerFactory = null) : ICronographStore
{
    const string Schema = """
        select pg_advisory_xact_lock(hashtext('cronograph'), 0);
        create schema if not exists cronograph;
        create table if not exists cronograph.job (
            name text primary key,
            class_name text not null,
            timing_type text not null,
            cron text not null,
            time_span interval not null,
            time_zone text not null,
            is_singleton boolean not null,
            one_shot boolean not null,
            state text not null,
            next_run_at timestamptz,
            last_run_at timestamptz,
            last_run_state text not null,
            last_run_message text not null
        );
        """;

    readonly SemaphoreSlim initializing = new(1, 1);
    bool initialized;

    /// <summary>Creates the schema and its table when they are missing; safe to call from every host at once.</summary>
    public async Task Initialize(CancellationToken cancellationToken)
    {
        if (initialized)
            return;
        await initializing.WaitAsync(cancellationToken);
        try
        {
            if (initialized)
                return;
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var command = new NpgsqlCommand(Schema, connection, transaction))
                await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            initialized = true;
        }
        finally
        {
            initializing.Release();
        }
    }

    const string Columns = """
        name, class_name, timing_type, cron, time_span, time_zone, is_singleton, one_shot, state,
        next_run_at, last_run_at, last_run_state, last_run_message
        """;

    public async Task UpsertJob(Job job, CancellationToken cancellationToken)
    {
        await Initialize(cancellationToken);
        await using var command = dataSource.CreateCommand($"""
            insert into cronograph.job ({Columns})
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13)
            on conflict (name) do update set
                class_name = excluded.class_name, timing_type = excluded.timing_type, cron = excluded.cron,
                time_span = excluded.time_span, time_zone = excluded.time_zone, is_singleton = excluded.is_singleton,
                one_shot = excluded.one_shot, state = excluded.state, next_run_at = excluded.next_run_at,
                last_run_at = excluded.last_run_at, last_run_state = excluded.last_run_state,
                last_run_message = excluded.last_run_message
            """);
        command.Parameters.Add(new() { Value = job.Name });
        command.Parameters.Add(new() { Value = job.ClassName ?? "" });
        command.Parameters.Add(new() { Value = job.TimingType.ToString() });
        command.Parameters.Add(new() { Value = job.CronString ?? "" });
        command.Parameters.Add(new() { Value = job.TimeSpan });
        command.Parameters.Add(new() { Value = job.TimeZoneId ?? "" });
        command.Parameters.Add(new() { Value = job.IsSingleton });
        command.Parameters.Add(new() { Value = job.OneShot });
        command.Parameters.Add(new() { Value = job.State.ToString() });
        command.Parameters.Add(new() { Value = ToDatabase(job.NextJobRunTime), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new() { Value = ToDatabase(job.LastJobRunTime), NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.TimestampTz });
        command.Parameters.Add(new() { Value = job.LastJobRunState.ToString() });
        command.Parameters.Add(new() { Value = job.LastJobRunMessage ?? "" });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<Job?> GetJob(string jobName, CancellationToken cancellationToken) =>
        (await Read($"select {Columns} from cronograph.job where name = $1", jobName, cancellationToken)).SingleOrDefault();

    public async Task<IEnumerable<Job>> GetJobs(CancellationToken cancellationToken) =>
        await Read($"select {Columns} from cronograph.job order by name", null, cancellationToken);

    public async Task RemoveJob(string jobName, CancellationToken cancellationToken)
    {
        await Initialize(cancellationToken);
        await using var command = dataSource.CreateCommand("delete from cronograph.job where name = $1");
        command.Parameters.Add(new() { Value = jobName });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    async Task<List<Job>> Read(string sql, string? name, CancellationToken cancellationToken)
    {
        await Initialize(cancellationToken);
        await using var command = dataSource.CreateCommand(sql);
        if (name != null)
            command.Parameters.Add(new() { Value = name });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var jobs = new List<Job>();
        while (await reader.ReadAsync(cancellationToken))
            jobs.Add(new Job
            {
                Name = reader.GetString(0),
                ClassName = reader.GetString(1),
                TimingType = Enum.Parse<TimingTypes>(reader.GetString(2)),
                CronString = reader.GetString(3),
                TimeSpan = reader.GetFieldValue<TimeSpan>(4),
                TimeZoneId = reader.GetString(5),
                IsSingleton = reader.GetBoolean(6),
                OneShot = reader.GetBoolean(7),
                State = Enum.Parse<JobStates>(reader.GetString(8)),
                NextJobRunTime = FromDatabase(reader, 9),
                LastJobRunTime = FromDatabase(reader, 10),
                LastJobRunState = Enum.Parse<JobRunStates>(reader.GetString(11)),
                LastJobRunMessage = reader.GetString(12)
            });
        return jobs;
    }

    // Cronograph marks "no time" with DateTimeOffset.MinValue; the table says it with null.
    static object ToDatabase(DateTimeOffset time) => time == DateTimeOffset.MinValue ? DBNull.Value : time.ToUniversalTime();

    static DateTimeOffset FromDatabase(NpgsqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? DateTimeOffset.MinValue : reader.GetFieldValue<DateTimeOffset>(ordinal);

    public Task UpsertJobRun(JobRun jobRun, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task AddLog(LogLine logLine) => Task.CompletedTask;
    public Task<IEnumerable<JobRun>> GetJobRuns(Job job, CancellationToken cancellationToken) => Task.FromResult(Enumerable.Empty<JobRun>());
    public Task<IEnumerable<LogLine>> GetLog(string jobRunId, int skip = 0, int take = 100, CancellationToken cancellationToken = default) =>
        Task.FromResult(Enumerable.Empty<LogLine>());

    PostgresAdvisoryLock? advisoryLock;

    /// <summary>One lock per store, since the connections holding its locks must outlive each call.</summary>
    public ICronographLock GetLock() =>
        LazyInitializer.EnsureInitialized(ref advisoryLock, () => new PostgresAdvisoryLock(dataSource, this));

    public ILogger GetLogger(JobRun jobRun) =>
        loggerFactory?.CreateLogger($"Cronograph.Jobs.{jobRun.JobName}") ?? NullLogger.Instance;
}
