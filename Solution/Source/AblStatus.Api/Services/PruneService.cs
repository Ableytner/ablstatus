using AblStatus.Api.Configuration;
using AblStatus.DataAccess;

namespace AblStatus.Api.Services;

/// <summary>
/// Prunes metric history older than the configured retention window. Runs once
/// at startup and then exactly once per day.
/// </summary>
public sealed class PruneService(
    Store store,
    AblStatusOptions options,
    ILogger<PruneService> logger) : CyclicBackgroundService(logger)
{
    protected override string Name => nameof(PruneService);
    protected override TimeSpan CycleTime => TimeSpan.FromDays(1);

    protected override Task Initialize() => Task.CompletedTask;

    protected override Task Cyclic()
    {
        try
        {
            var n = store.PruneMetrics(DateTime.UtcNow - options.PruneAfterDuration);
            if (n > 0)
            {
                logger.LogInformation("pruned {Count} metric points older than {Span}", n, options.PruneAfterDuration);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "prune failed");
        }

        return Task.CompletedTask;
    }
}
