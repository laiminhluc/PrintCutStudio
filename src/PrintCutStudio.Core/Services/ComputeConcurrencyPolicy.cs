namespace PrintCutStudio.Core.Services;

/// <summary>
/// Resolves balanced CPU worker concurrency so compute-heavy nesting and toolpath sorting scale across
/// available cores while leaving headroom for Windows, WPF UI, and background RIP/print apps.
/// </summary>
public static class ComputeConcurrencyPolicy
{
    public static int LogicalProcessorCount => Math.Max(1, Environment.ProcessorCount);

    public static int ResolveWorkerCount(int? requestedMaxDegree = null, int? logicalProcessorCountOverride = null)
    {
        int logical = Math.Max(1, logicalProcessorCountOverride ?? LogicalProcessorCount);
        if (requestedMaxDegree.HasValue && requestedMaxDegree.Value > 0)
            return Math.Clamp(requestedMaxDegree.Value, 1, logical);

        if (logical <= 2)
            return 1;
        if (logical <= 8)
            return logical - 1;

        return Math.Min(16, logical - 2);
    }

    public static int GetReservedThreadCount(int? logicalProcessorCountOverride = null)
    {
        int logical = Math.Max(1, logicalProcessorCountOverride ?? LogicalProcessorCount);
        return Math.Max(0, logical - ResolveWorkerCount(null, logical));
    }

    public static ParallelOptions CreateParallelOptions(int workerCount, CancellationToken cancellationToken = default) => new()
    {
        MaxDegreeOfParallelism = Math.Max(1, workerCount),
        CancellationToken = cancellationToken
    };
}
