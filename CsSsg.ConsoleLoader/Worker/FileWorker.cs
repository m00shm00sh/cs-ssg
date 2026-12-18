using System.Net;
using Microsoft.Extensions.Logging;

namespace CsSsg.ConsoleLoader.Worker;

internal partial class FileWorker(ILoggerFactory loggerFactory, IEntryWorker worker, Client client)
{
    internal const int BatchSize = 50;

    private readonly ILogger<FileWorker> _logger = loggerFactory.CreateLogger<FileWorker>();

    internal abstract class FileResult
    {
        public abstract string Line();
        public abstract int Offset { get; }

        public override string ToString() => Line();
    }

    internal class SuccessResult(string slugName) : FileResult
    {
        public override string Line() => $"Success: {slugName}";
        public override int Offset => "Success: ".Length;
    }

    internal class ErrorResult(string failMessage) : FileResult
    {
        public override string Line() => $"Error: {failMessage}";
        public override int Offset => "Error: ".Length;
    }

    public async Task<bool> HandleFilesAsync(IReadOnlyList<(string File, DateTime LastWriteUtc)> files,
        CancellationToken token)
    {
        var entries = new List<(string File, IAsyncDisposable Entry)>();
        try
        {
            foreach (var (file, lastWriteUtc) in files)
            {
                LogProcessingFile(file, lastWriteUtc);
                token.ThrowIfCancellationRequested();
                var entryResult = await worker.PrepareEntryFromFileAsync(file, token);
                if (entryResult.Case is ErrorResult prepareError)
                {
                    LogFileResult(file, prepareError);
                    return false;
                }

                entries.Add((file, (IAsyncDisposable)entryResult.Case));
            }

            if (entries.Count == 0)
                return true;

            IReadOnlyList<EntryOpResult> upserts;
            try
            {
                upserts = await worker.BulkUpsertAsync(entries.Select(entry => entry.Entry).ToList(), client,
                    token);
            }
            catch (HttpRequestException e)
            {
                foreach (var (file, _) in entries)
                    LogFileResult(file, new ErrorResult($"{(int?)e.StatusCode}: {e.Message}"));
                LogBatchOutcome(entries.Count, succeeded: 0, failed: entries.Count, tagFailed: 0);
                return false;
            }

            var successfulIndexes = new List<int>();
            for (var index = 0; index < entries.Count; index++)
            {
                if (index < upserts.Count && upserts[index].Success && upserts[index].Slug is not null)
                    successfulIndexes.Add(index);
            }

            var tagErrors = new Dictionary<int, string>();
            if (successfulIndexes.Count > 0)
            {
                try
                {
                    var slugs = successfulIndexes.Select(index => upserts[index].Slug!).ToList();
                    var results = await worker.BulkSetTagsAsync(slugs, client, token);
                    for (var i = 0; i < successfulIndexes.Count && i < results.Count; i++)
                    {
                        if (results[i] is { } error)
                            tagErrors[successfulIndexes[i]] = error;
                    }
                }
                catch (HttpRequestException e)
                {
                    foreach (var index in successfulIndexes)
                        tagErrors[index] = $"{(int?)e.StatusCode}: {e.Message}";
                }
            }

            var allSucceeded = true;
            var succeededCount = 0;
            var failedCount = 0;
            var tagFailedCount = 0;
            for (var index = 0; index < entries.Count; index++)
            {
                FileResult result;
                if (index >= upserts.Count || !upserts[index].Success)
                    result = new ErrorResult(index < upserts.Count
                        ? upserts[index].Error ?? "bulk upsert failed"
                        : "missing bulk upsert result");
                else if (tagErrors.TryGetValue(index, out var tagError))
                {
                    result = new ErrorResult(tagError);
                    tagFailedCount++;
                }
                else
                    result = new SuccessResult(upserts[index].Slug!);

                LogFileResult(entries[index].File, result);
                if (result is ErrorResult)
                {
                    allSucceeded = false;
                    failedCount++;
                }
                else
                {
                    succeededCount++;
                }
            }

            LogBatchOutcome(entries.Count, succeededCount, failedCount, tagFailedCount);
            return allSucceeded;
        }
        finally
        {
            foreach (var (_, entry) in entries)
                await entry.DisposeAsync();
        }
    }

    [LoggerMessage(LogLevel.Information, "processing file: {fileName}; mtime={mTime}")]
    partial void LogProcessingFile(string fileName, DateTime mTime);

    [LoggerMessage(LogLevel.Information, "{file}: {result}")]
    partial void LogFileResult(string file, FileResult result);

    [LoggerMessage(LogLevel.Information,
        "batch complete: total={total}, succeeded={succeeded}, failed={failed}, tagFailed={tagFailed}")]
    partial void LogBatchOutcome(int total, int succeeded, int failed, int tagFailed);
}
