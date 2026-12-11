using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

using CsSsg.Src.Post;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Shared parsing wrapper for the post and media manage command forms.
/// </summary>
internal static class ManageCommandForms
{
    internal static async Task<IResult> SubmitAsync<TCommand>(IFormCollection form,
        IManageCommand.FormFrom formFrom, Func<TCommand, Task<IResult>> execute)
        where TCommand : IManageCommand
    {
        var parsed = IManageCommand.FromForm(form, formFrom);
        return await parsed.MatchAsync(
            command => execute((TCommand)command),
            error => Task.FromResult<IResult>(TypedResults.BadRequest(error.Message)));
    }
}
