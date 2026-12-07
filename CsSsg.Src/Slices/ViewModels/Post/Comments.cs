using CsSsg.Src.Filters;

using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Html;

namespace CsSsg.Src.Slices.ViewModels.Post;

/// <summary>
/// The comments section of a rendered blog entry. Action links are <c>null</c> when the current request does not
/// have the corresponding permission.
/// </summary>
public sealed record BlogEntryComments(
    IReadOnlyCollection<CommentView> Roots,
    string? CreateAction,
    string SignInLink,
    AntiforgeryTokenSet Antiforgery);

/// <summary>
/// Per-request comment view. Reply and action links are resolved from the request's <see cref="CommentAccessLevel"/>
/// and whether the request is authenticated.
/// </summary>
public sealed record CommentView(
    Guid Id,
    string AuthorHandle,
    DateTimeOffset LastModified,
    int RevisionCount,
    HtmlString Contents,
    bool IsRedacted,
    CommentAccessLevel AccessLevel,
    IReadOnlyCollection<CommentView> Replies,
    string? HistoryLink,
    string? EditAction,
    string? ReplyAction,
    string? RedactAction,
    string? DeleteAction,
    AntiforgeryTokenSet Antiforgery,
    bool IsEditing,
    string EditContents,
    bool IsReplying);

/// <summary>
/// A rendered comment revision for the history page.
/// </summary>
public sealed record CommentRevisionView(int Number, DateTimeOffset Created, HtmlString Contents);

/// <summary>
/// The comment history page.
/// </summary>
public sealed record CommentHistory(
    PostLayout Header,
    string PostLink,
    Guid CommentId,
    IReadOnlyCollection<CommentRevisionView> Revisions);
