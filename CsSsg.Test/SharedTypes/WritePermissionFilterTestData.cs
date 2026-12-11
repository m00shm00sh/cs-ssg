using Microsoft.AspNetCore.Http.HttpResults;

using CsSsg.Src.Filters;

namespace CsSsg.Test.SharedTypes;

internal static class WritePermissionFilterTestData
{
    internal static IList<object?[]> Data()
    {
        List<object?[]> data =
        [ // [ AccessLevel? existingAccess, bool createUser, Type<? : IResult>? ExpectedResult ]
            [null, false, typeof(NotFound)], // anonymous user attempts to create new post
            [null, true, null], // known user attempts to create new post
        ];
        data.AddRange(
            ((AccessLevel[])[AccessLevel.Read, AccessLevel.None]).SelectMany(a =>
                    (bool[])[false, true],
                // (b=anonymous|known) user attempts to edit post given (a=RO|None) perms
                (a, b) => (object?[])[a, b, typeof(ForbidHttpResult)])
        );

        data.AddRange(
            ((AccessLevel[])[AccessLevel.Write, AccessLevel.FullControl]).SelectMany(a =>
                    (bool[])[false, true],
                // (b=anonymous|known) user attempts to edit post given (a=Write|FullControl) perms
                (a, b) => (object?[])[a, b, null])
        );
        return data;
    }
}
