using System.Diagnostics;

using Microsoft.Extensions.Options;

using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.SharedTypes;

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
    /// How old an in-flight record must be before it is eligible for collection. Must comfortably exceed the
    /// longest possible time between saving a blob and committing the metadata that references it.
    /// </summary>
    public TimeSpan GracePeriod { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Maximum number of journal rows to process per page and blobs to delete per handler call.</summary>
    public int BatchSize { get; set; } = 500;
}

/// <summary>
/// Periodically resolves entries in the transient in-flight blob journal. A record that is still present after
/// the grace period is either an abandoned save or a delete whose storage step failed.
/// </summary>
internal sealed class MediaBlobGarbageCollector(
    IServiceScopeFactory scopeFactory,
    Resolver resolver,
    IOptions<MediaBlobGcOptions> options,
    ILogger<MediaBlobGarbageCollector> logger,
    AppMetrics metrics) : BackgroundService
{
    private readonly MediaBlobGcOptions _options = options.Value;
    private readonly AppMetrics _metrics = metrics;

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            MediaBlobGcLogging.LogDisabled(logger);
            return;
        }

        if (!resolver.HasHandlers)
        {
            MediaBlobGcLogging.LogNoHandlers(logger);
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                MediaBlobGcLogging.LogSweepFailed(logger, ex);
            }

            try
            {
                await Task.Delay(_options.Interval, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task SweepAsync(CancellationToken token)
    {
        using var activity = AppTelemetry.ActivitySource.StartActivity("media.gc.sweep", ActivityKind.Internal);
        _metrics.MediaGcSweeps.Add(1);

        try
        {
            using var operation = RepositoryOperation.Start("repo.media.gc.sweep", "delete");
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var conns = new StorageConnections(db);
            var cutoff = DateTime.UtcNow - _options.GracePeriod;

            var deleted = await CleanAsync(resolver, conns, cutoff, _options.BatchSize, logger, token);
            operation.SetResult("success");
            _metrics.MediaGcDeletedBlobs.Add(deleted);
            activity?.SetTag("csssg.result", "success");
            if (deleted > 0)
                MediaBlobGcLogging.LogSwept(logger, deleted);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            activity?.SetTag("csssg.result", "cancelled");
            throw;
        }
        catch
        {
            _metrics.MediaGcFailures.Add(1);
            activity?.SetTag("csssg.result", "error");
            activity?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
    }

    /// <summary>
    /// Processes stale in-flight journal records in pages, without listing the storage handlers.
    /// </summary>
    /// <remarks>
    /// For each page the referenced locations are queried by candidate set only, so the sweep cost is
    /// proportional to the number of stale records rather than the total number of blobs and revisions.
    /// Referenced records are treated as completed saves and forgotten. Unreferenced records are deleted
    /// through the regular handler delete path; the record is removed only when the handler confirms the
    /// blob is gone.
    /// </remarks>
    /// <returns>the number of blobs the handlers reported as deleted</returns>
    internal static async Task<int> CleanAsync(Resolver resolver, StorageConnections conns, DateTime cutoff,
        int batchSize, ILogger logger, CancellationToken token)
    {
        if (batchSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(batchSize));

        var deleted = 0;
        var cleared = 0;
        var afterStartedAt = default(DateTime);
        var afterLocation = string.Empty;

        while (true)
        {
            var page = await conns.DbContext.ListStaleInflightBlobsAsync(cutoff, afterStartedAt, afterLocation,
                batchSize, token);
            if (page.Count == 0)
                break;

            // advance the cursor before doing any work so a page that leaves failed rows behind cannot cause
            // this sweep to spin on the same records; they are retried on the next sweep
            var last = page[^1];
            afterStartedAt = last.StartedAt;
            afterLocation = last.Location;

            var locations = page.Select(r => r.Location).ToList();
            var referenced = await conns.DbContext.ListReferencedLocationsAsync(locations, token);

            // a stale record whose blob is referenced is a completed save (or a superseded delete): forget the
            // record but keep the blob
            var completed = locations.Where(referenced.Contains).ToList();
            if (completed.Count != 0)
            {
                await conns.DbContext.RemoveInflightBlobsAsync(completed, token);
                cleared += completed.Count;
            }

            var orphans = locations.Where(location => !referenced.Contains(location)).ToList();
            if (orphans.Count == 0)
                continue;

            var results = await resolver.DeleteBlobsAsync(conns, orphans, token);
            var finished = new List<string>();
            foreach (var (uri, failure) in results)
            {
                if (failure == default)
                {
                    deleted++;
                    finished.Add(uri);
                }
                else if (failure == Failure.NotFound)
                {
                    // the blob was already gone; the record can still be retired
                    finished.Add(uri);
                }
                else
                {
                    MediaBlobGcLogging.LogDeleteFailed(logger, uri, failure);
                }
            }

            if (finished.Count != 0)
                await conns.DbContext.RemoveInflightBlobsAsync(finished, token);
        }

        if (cleared > 0)
            MediaBlobGcLogging.LogClearedCompleted(logger, cleared);
        return deleted;
    }
}

internal static partial class MediaBlobGcLogging
{
    [LoggerMessage(LogLevel.Information, "media blob garbage collector is disabled")]
    internal static partial void LogDisabled(ILogger logger);

    [LoggerMessage(LogLevel.Information, "no media storage handlers; blob garbage collection will not run")]
    internal static partial void LogNoHandlers(ILogger logger);

    [LoggerMessage(LogLevel.Information, "swept {count} orphaned media blobs")]
    internal static partial void LogSwept(ILogger logger, int count);

    [LoggerMessage(LogLevel.Information, "cleared {count} completed in-flight blob records")]
    internal static partial void LogClearedCompleted(ILogger logger, int count);

    [LoggerMessage(LogLevel.Error, "failed to delete orphaned media blob {uri}: {failure}")]
    internal static partial void LogDeleteFailed(ILogger logger, string uri, Failure failure);

    [LoggerMessage(LogLevel.Error, "media blob sweep failed")]
    internal static partial void LogSweepFailed(ILogger logger, Exception exception);
}
