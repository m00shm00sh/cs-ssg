using System.Text.Json;
using CsSsg.Src.Post;

namespace CsSsg.ConsoleLoader.Worker;

internal class PostWorker : IEntryWorker
{
    public async Task<LanguageExt.Either<FileWorker.ErrorResult, IAsyncDisposable>> PrepareEntryFromFileAsync(
        string file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        string contents;
        try
        {
            contents = await File.ReadAllTextAsync(file, token);
        }
        catch (Exception e)
        {
            return new FileWorker.ErrorResult($"read failed: {e.Message}");
        }

        var h1 = MarkdownHandler.InferTitleOfMarkdownViaH1(contents);
        if (h1 is null)
            return new FileWorker.ErrorResult("could not infer title from first heading");

        var request = new Contents(
            Title: h1,
            Body: contents
        );
        IAsyncDisposable entry = new PostEntry(request);
        return LanguageExt.Either<FileWorker.ErrorResult, IAsyncDisposable>.Right(entry);
    }

    public async Task<IReadOnlyList<EntryOpResult>> BulkUpsertAsync(IReadOnlyList<IAsyncDisposable> entries,
        Client client, CancellationToken token)
    {
        var items = entries.Select((entry, index) =>
        {
            var contents = ((PostEntry)entry).Contents;
            return new Src.Bulk.BulkItem<Contents>(
                Id: $"post-{index}",
                Target: new Src.Bulk.BulkTarget(Slug: contents.ComputeSlugName()),
                Input: contents);
        }).ToList();
        var outcomes = await client.PostBulkJsonAsync("/api/v1/bulk/blog/upsert", items, token);
        return outcomes.Select(outcome =>
        {
            if (!outcome.Success)
                return EntryOpResult.Fail(outcome.ErrorMessage ?? $"{(int)outcome.Status}: bulk upsert failed");
            var slug = _extractSlug(outcome.Data);
            return slug is null
                ? EntryOpResult.Fail("bulk upsert response did not include a slug")
                : EntryOpResult.Ok(slug);
        }).ToList();
    }

    public async Task<IReadOnlyList<string?>> BulkSetTagsAsync(IReadOnlyList<string> slugs, Client client,
        CancellationToken token)
    {
        var command = new IManageCommand.SetTags(new IManageCommand.PostTags
        {
            Visibility = IManageCommand.PostVisibility.Public
        });
        var items = slugs.Select((slug, index) => new Src.Bulk.BulkItem<IManageCommand.SetTags>(
            Id: $"tags-{index}",
            Target: new Src.Bulk.BulkTarget(Slug: slug),
            Input: command)).ToList();
        var outcomes = await client.PostBulkJsonAsync("/api/v1/bulk/blog/tags", items, token);
        return outcomes.Select(outcome => outcome.Success
            ? null
            : outcome.ErrorMessage ?? $"{(int)outcome.Status}: bulk tag update failed").ToList();
    }

    private static string? _extractSlug(JsonElement? data)
        => data is { ValueKind: JsonValueKind.Object } element
           && element.TryGetProperty("slug", out var slug)
            ? slug.GetString()
            : null;

    /// <summary>
    /// Wraps post contents so every prepared entry shares the same dispose contract as media entries.
    /// </summary>
    private readonly record struct PostEntry(Contents Contents) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
