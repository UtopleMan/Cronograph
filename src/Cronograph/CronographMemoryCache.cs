using Cronograph.Shared;
using Cronos;
using Microsoft.Extensions.Logging;

namespace Cronograph;

public class CronographMemoryCache
{
    private readonly Dictionary<string, JobFunction> jobFunctions = new();
    public void UpsertJobFunction(JobFunction jobFunction)
    {
        lock (jobFunctions)
            jobFunctions[jobFunction.JobName] = jobFunction;
    }
    public JobFunction? GetJobFunction(string name)
    {
        lock (jobFunctions)
            return jobFunctions.GetValueOrDefault(name);
    }
    public void RemoveJobFunction(string name)
    {
        lock (jobFunctions)
            jobFunctions.Remove(name);
    }
}
public record JobFunction(string JobName, Func<ILogger, CancellationToken, Task> Action, TimingTypes TimingType, CronExpression? CronExpression, TimeSpan? TimeSpan);
