using System.Collections.Concurrent;
using Cronograph.Shared;
using Npgsql;

namespace Cronograph.Postgres;

/// <summary>
/// Holds a job to one firing across hosts with a session-level Postgres advisory lock, keyed in a
/// keyspace of its own (two int keys) so it never meets an application's single-key advisory locks.
/// The connection that took the lock is kept open until the job is unlocked.
/// </summary>
public sealed class PostgresAdvisoryLock(NpgsqlDataSource dataSource, PostgresCronographStore store) : ICronographLock
{
    const string Key = "hashtext('cronograph'), hashtext($1)";
    readonly ConcurrentDictionary<string, NpgsqlConnection> held = new();

    public Task Initialize(CancellationToken cancellationToken) => store.Initialize(cancellationToken);

    public async Task<bool> TryLock(Job job, CancellationToken cancellationToken)
    {
        if (held.ContainsKey(job.Name))
            return false;
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = new NpgsqlCommand($"select pg_try_advisory_lock({Key})", connection);
            command.Parameters.Add(new() { Value = job.Name });
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))! && held.TryAdd(job.Name, connection))
                return true;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        await connection.DisposeAsync();
        return false;
    }

    public async Task Unlock(Job job)
    {
        if (!held.TryRemove(job.Name, out var connection))
            return;
        await using (connection)
        {
            await using var command = new NpgsqlCommand($"select pg_advisory_unlock({Key})", connection);
            command.Parameters.Add(new() { Value = job.Name });
            await command.ExecuteScalarAsync();
        }
    }
}
