using Microsoft.Extensions.Logging;
using HeyRed.Mime;
using LanguageExt;

using Entry = CsSsg.Src.Media.Entry;
using MObject = CsSsg.Src.Media.Object;

namespace CsSsg.ConsoleLoader.Worker;

internal class MediaWorker(ILoggerFactory loggerFactory) : IEntryWorker
{

    private sealed record FileData(FileStream Content, string Filename) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Content.DisposeAsync();
    }
    
    public async Task<Either<FileWorker.ErrorResult, IAsyncDisposable>> PrepareEntryFromFileAsync(
        string file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var stream = File.OpenRead(file);
        var ownershipTransferred = false;
        try
        {
            var filename = Path.GetFileName(file);
            var cType = MimeTypesMap.GetMimeType(filename);

            if (cType is null)
                return new FileWorker.ErrorResult($"could not infer type for {filename}");

            var metadata = new MObject(cType, ":inline:", stream.Length);
            IAsyncDisposable entry = new FileData(new FileStream(metadata, stream), filename);
            ownershipTransferred = true;
            return Either<FileWorker.ErrorResult, IAsyncDisposable>.Right(entry);
        }
        finally
        {
            if (!ownershipTransferred)
                await stream.DisposeAsync();
        }
    }

    public Task<FileWorker.FileResult> TryUpdateAsync(IAsyncDisposable entry, Client client, CancellationToken token)
        => FileWorker.TryRequest(async () =>
        {
            var data = (FileData)entry;
            var slugName = Entry.SlugifyFilename(data.Filename);
            await client.PutFileNoResponseAsync($"/api/v1/media/{slugName}", data.Content, token);
            return slugName;
        });

    public Task<FileWorker.FileResult> TryCreateAsync(IAsyncDisposable entry, Client client, CancellationToken token)
        => FileWorker.TryRequest(async () =>
        {
            var data = (FileData)entry;
            var result = await client.PostFileAsync<string>("/api/v1/media", data.Content, data.Filename, token);
            return result!;
        });
    
    public string TagsLink(string slug)
        => $"/api/v1/media/{slug}/tags";
}