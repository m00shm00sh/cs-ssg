using Microsoft.Extensions.Logging;
using LanguageExt;

using CsSsg.Src.Post;

namespace CsSsg.ConsoleLoader.Worker;

internal class PostWorker(ILoggerFactory loggerFactory) : IEntryWorker {
    
    public async Task<Either<FileWorker.ErrorResult, IAsyncDisposable>> PrepareEntryFromFileAsync(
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

        var request = new Contents
        {
            Title = h1,
            Body = contents
        };
        IAsyncDisposable entry = new PostEntry(request);
        return Either<FileWorker.ErrorResult, IAsyncDisposable>.Right(entry);
    }

    public Task<FileWorker.FileResult> TryUpdateAsync(IAsyncDisposable entry, Client client, CancellationToken token)
        => FileWorker.TryRequest(async () =>
        {
            var contents = ((PostEntry)entry).Contents;
            var slugName = contents.ComputeSlugName();
            await client.PutJsonNoResponseAsync($"/api/v1/blog/{slugName}", contents, token);
            return slugName;
        });

    public Task<FileWorker.FileResult> TryCreateAsync(IAsyncDisposable entry, Client client, CancellationToken token)
        => FileWorker.TryRequest(async () =>
        {
            var contents = ((PostEntry)entry).Contents;

            var result = await client.PostJsonAsync<Contents, string>("/api/v1/blog", contents, token);
            return result!;
        });
    
    public string TagsLink(string slug)
        => $"/api/v1/blog/{slug}/tags";

    /// <summary>
    /// Wraps post contents so every prepared entry shares the same dispose contract as media entries.
    /// </summary>
    private readonly record struct PostEntry(Contents Contents) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}