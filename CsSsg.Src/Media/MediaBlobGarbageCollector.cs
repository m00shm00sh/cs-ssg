using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using CsSsg.Src.Db;

namespace CsSsg.Src.Media;

/// <summary>
/// Configuration for the orphaned media blob sweep.
/// </summary>
internal sealed class MediaBlobGcOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>How long to wait between sweeps.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// How old a blob must be before it can be collected. Must comfortably exceed the longest possible
    /// time between saving a blob and committing the metadata that references it.
    /// </summary>
    public TimeSpan GracePeriod { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Maximum number of blobs to collect per query.</summary>
    public int BatchSize { get; set; } = 500;
}

/// <summary>
/// Periodically deletes blobs that no media revision references. Blobs are written before their metadata
/// transaction, so crashes, cancellation, or unverifiable commits can leave orphans behind.
/// </summary>
internal sealed class MediaBlobGarbageCollector(
    IServiceScopeFactory scopeFactory,
    IOptions<MediaBlobGcOptions> options,
    ILogger<MediaBlobGarbageCollector> logger) : BackgroundService
{
    private readonly MediaBlobGcOptions _options = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            MediaBlobGcLogging.LogDisabled(logger);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                MediaBlobGcLogging.LogSweepFailed(logger, ex);
            }

            try
            {
                await Task.Delay(_options.Interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task SweepAsync(CancellationToken token)
    {
        var cutoff = DateTime.UtcNow - _options.GracePeriod;
        var deleted = 0;

        while (true)
        {
            using var scope = scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conn = await repo.GetPostgresConnectionAsync(token);

            var candidates = await conn.ListOrphanedMediaBlobIdsAsync(cutoff, _options.BatchSize, token);
            if (candidates.Count == 0)
                break;

            var batchDeleted = await conn.DeleteOrphanedMediaBlobsAsync(candidates, cutoff, token);
            deleted += batchDeleted.Count;

            if (candidates.Count < _options.BatchSize)
                break;
        }

        if (deleted > 0)
            MediaBlobGcLogging.LogSwept(logger, deleted);
    }
}

internal static partial class MediaBlobGcLogging
{
    [LoggerMessage(LogLevel.Information, "media blob garbage collector is disabled")]
    internal static partial void LogDisabled(ILogger logger);

    [LoggerMessage(LogLevel.Information, "swept {count} orphaned media blobs")]
    internal static partial void LogSwept(ILogger logger, int count);

    [LoggerMessage(LogLevel.Error, "media blob sweep failed")]
    internal static partial void LogSweepFailed(ILogger logger, Exception exception);
}
