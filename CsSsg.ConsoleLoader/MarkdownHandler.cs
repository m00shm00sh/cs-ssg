using Markdig;
using Markdig.Syntax;
using MarkdigExtensions.Query;

using SrcMarkdownHandler = CsSsg.Src.Blog.MarkdownHandler;

namespace CsSsg.ConsoleLoader;

internal static class MarkdownHandler
{
    public static string? InferTitleOfMarkdownViaH1(string markdown)
        => Markdown.Parse(markdown, SrcMarkdownHandler.Pipeline).Title;
}

file static class MarkdownExtensions
{
    extension(MarkdownDocument md)
    {
        public string? Title
            => md.AsQueryable()
                .GetHeadings(1)
                .Select(n => n.Value)
                .FirstOrDefault(t => !string.IsNullOrEmpty(t));
    }
}
