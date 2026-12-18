using System.Text.Json;
using HeyRed.Mime;
using LanguageExt;

using Entry = CsSsg.Src.Media.Entry;

namespace CsSsg.ConsoleLoader.Worker;

internal class MediaWorker : IEntryWorker
{
    private sealed record MediaEntry(string Path, string Filename, string ContentType, string Slug)
        : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    public Task<Either<FileWorker.ErrorResult, IAsyncDisposable>> PrepareEntryFromFileAsync(
        string file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (!File.Exists(file))
            return Task.FromResult<Either<FileWorker.ErrorResult, IAsyncDisposable>>(
                new FileWorker.ErrorResult($"file not found: {file}"));

        var filename = Path.GetFileName(file);
        var cType = MimeTypesMap.GetMimeType(filename);
        if (cType is null)
            return Task.FromResult<Either<FileWorker.ErrorResult, IAsyncDisposable>>(
                new FileWorker.ErrorResult($"could not infer type for {filename}"));

        var slug = Entry.SlugifyFilename(filename);
        IAsyncDisposable entry = new MediaEntry(file, filename, cType, slug);
        return Task.FromResult<Either<FileWorker.ErrorResult, IAsyncDisposable>>(
            Either<FileWorker.ErrorResult, IAsyncDisposable>.Right(entry));
    }

    public async Task<IReadOnlyList<EntryOpResult>> BulkUpsertAsync(IReadOnlyList<IAsyncDisposable> entries,
        Client client, CancellationToken token)
    {
        var uploads = entries.Select((entry, index) =>
        {
            var data = (MediaEntry)entry;
            return new MediaUpload($"media-{index}", data.Slug, data.Path, data.Filename, data.ContentType);
        }).ToList();
        var outcomes = await client.PostBulkMediaUpsertAsync(uploads, token);
        return outcomes.Select((outcome, index) =>
        {
            if (!outcome.Success)
                return EntryOpResult.Fail(outcome.ErrorMessage ?? $"{(int)outcome.Status}: bulk upsert failed");
            var slug = _extractSlug(outcome.Data) ?? uploads[index].Slug;
            return EntryOpResult.Ok(slug);
        }).ToList();
    }

    public async Task<IReadOnlyList<string?>> BulkSetTagsAsync(IReadOnlyList<string> slugs, Client client,
        CancellationToken token)
    {
        // Media forbids the Public visibility enum value, but adding the public tag through Tags makes it public.
        var command = new Src.Post.IManageCommand.SetTags(new Src.Post.IManageCommand.PostTags
        {
            Visibility = Src.Post.IManageCommand.PostVisibility.Tags,
            Tags = ["public"]
        });
        var items = slugs.Select((slug, index) => new Src.Bulk.BulkItem<Src.Post.IManageCommand.SetTags>(
            Id: $"tags-{index}",
            Target: new Src.Bulk.BulkTarget(Slug: slug),
            Input: command)).ToList();
        var outcomes = await client.PostBulkJsonAsync("/api/v1/bulk/media/tags", items, token);
        return outcomes.Select(outcome => outcome.Success
            ? null
            : outcome.ErrorMessage ?? $"{(int)outcome.Status}: bulk tag update failed").ToList();
    }

    private static string? _extractSlug(JsonElement? data)
        => data is { ValueKind: JsonValueKind.Object } element
           && element.TryGetProperty("slug", out var slug)
            ? slug.GetString()
            : null;
}
