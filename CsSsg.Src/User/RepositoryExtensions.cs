using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using CsSsg.Src.Auth;
using LanguageExt;
using Microsoft.EntityFrameworkCore;

using CsSsg.Src.Db;
using CsSsg.Src.SharedTypes;

namespace CsSsg.Src.User;
using Role = (RoleNamespace, string);

internal static class RepositoryExtensions
{
    internal record UserClaims(Guid Id, List<Role> Roles);

    internal const string TAG_SPECIAL_CREATE_POST = "create-post";
    internal const string TAG_SPECIAL_CREATE_MEDIA = "create-media";

    internal const string TAG_SPECIAL_BIG_UPLOAD = "big-upload/";

    private static readonly IReadOnlyList<Role> DefaultRoles =
    [
        (RoleNamespace.View, Post.RepositoryExtensions.TAG_PUBLIC),
        (RoleNamespace.View, Post.RepositoryExtensions.TAG_UNLISTED),
        (RoleNamespace.Search, Post.RepositoryExtensions.TAG_PUBLIC),
        (RoleNamespace.EditComment, Post.RepositoryExtensions.TAG_PUBLIC),
        (RoleNamespace.Special, TAG_SPECIAL_CREATE_POST),
        (RoleNamespace.Special, TAG_SPECIAL_CREATE_MEDIA),
    ];

    extension(AppDbContext ctx)
    {
        /// <summary>
        /// Creates a new user for a given <see cref="Request"/>.
        /// </summary>
        /// <param name="request">user details</param>
        /// <param name="passwordSvc">password hashing service</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the result of inserting, <see cref="Either"/> <see cref="Failure"/> or created <see cref="Guid"/>
        /// </returns>
        public async Task<Either<Failure, UserClaims>> CreateUserAsync(Request request,
            PasswordHasherRegistry passwordSvc, CancellationToken token)
        {
            var row = await request.ToDbRow(passwordSvc);
            var validity = row.CheckValidity(passwordSvc);
            if (validity is not null)
                return validity.Value;

            foreach (var (ns, tag) in DefaultRoles)
                row.Tags.Add(new UserRole
                {
                    Namespace = ns,
                    Tag = tag
                });
            await ctx.Users.AddAsync(row, token);
            var result = await ctx.TryToCommitChangesAsync(token);
            var claims = new UserClaims(row.Id, row.Tags.Select(r => (r.Namespace, r.Tag)).ToList());
            return result.ToEither(claims).Swap();
        }

        /// <summary>
        /// Logs in a user, returning either the found UUID or failure.
        /// </summary>
        /// <param name="req">user details</param>
        /// <param name="passwordSvc">password hashing service</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>
        ///     the result of login,
        ///     <see cref="Either"/> <see cref="Failure"/> or the authenticated user <see cref="UserClaims"/>
        /// </returns>
        public Task<Either<Failure, UserClaims>> LoginUserAsync(Request req, PasswordHasherRegistry passwordSvc,
            CancellationToken token)
            => ctx._doLoginUserAsync(req, passwordSvc, token);

        /// Finds user id by email alone. <b>This bypasses password checking and must be treated with care.</b>
        internal Task<Either<Failure, Guid>> FindUserByEmailAsync(string email, CancellationToken token)
            => ctx._doLoginUserAsync(new Request
                {
                    Email = email,
                    // ReSharper disable once NullableWarningSuppressionIsUsed
                    Password = null!
                }, passwordSvc: null, token: token, checkPassword: false, includeRoles: false)
                .MapAsync(uc => uc.Id);

        private async Task<Either<Failure, UserClaims>> _doLoginUserAsync(Request request,
            PasswordHasherRegistry? passwordSvc, CancellationToken token, bool checkPassword = true,
            bool includeRoles = true)
        {
            var query = ctx.Users.Where(u => u.Email == request.Email);
            if (includeRoles)
                query = query.Include(u => u.Tags);
            var row = await query
                .Select(u => new
                {
                    u.Id,
                    Roles = includeRoles ? u.Tags.Select(r => new { r.Namespace, r.Tag }) : null,
                    u.PassV2
                })
                .SingleOrDefaultAsync(token);
            if (row is null)
                return Failure.NotFound;
            if (checkPassword)
            {
                if (passwordSvc is null)
                    throw new InvalidOperationException("password service is required when checking passwords");
                if (!passwordSvc.CanHandleHashString(row.PassV2))
                    throw new InvalidOperationException("couldn't find hash handler");
                if (!await passwordSvc.VerifyHashString(request.Password, row.PassV2))
                    return Failure.NotPermitted;
            }
            var roles = row.Roles?.Select(Role (r) => (r.Namespace, r.Tag)).ToList() ?? [];
            return new UserClaims(row.Id, roles);
        }

        /// <summary>
        /// Finds a <see cref="UserEntry"/> for a given <see cref="Guid"/>, if one exists.
        /// </summary>
        /// <param name="userId">user id to query</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the <see cref="UserEntry"/>, if one exists, otherwise <c>None</c></returns>
        public async Task<Option<UserEntry>> FindEntryForUserAsync(Guid userId, CancellationToken token)
        {
            var row = await ctx.Users
                .Include(u => u.Tags)
                .FirstOrDefaultAsync(u => u.Id == userId, token);
            if (row is null)
                return Option<UserEntry>.None;
            return Option<UserEntry>.Some(new UserEntry
            {
                Email = row.Email,
                Roles = row.Tags.Select(Role (r) => (r.Namespace, r.Tag)).ToList(),
                CreatedAt = row.CreatedAt,
                UpdatedAt = row.UpdatedAt
            });
        }

        /// <summary>
        /// Updates user details for given user <see cref="Guid"/>.
        /// </summary>
        /// <param name="userId">user id to modify</param>
        /// <param name="newDetails">new user details</param>
        /// <param name="passwordSvc">password hashing service</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public async Task<Option<Failure>> UpdateUserAsync(Guid userId, Request newDetails,
            PasswordHasherRegistry passwordSvc, CancellationToken token)
        {
            var newRow = await newDetails.ToDbRow(passwordSvc);
            var validity = newRow.CheckValidity(passwordSvc);
            if (validity is not null)
                return validity.Value;
            var row = await ctx.Users.FindAsync([userId], token);
            if (row is null)
                return Failure.NotFound;
            row.Email = newRow.Email;
            row.PassV2 = newRow.PassV2;
            var result = await ctx.TryToCommitChangesAsync(token);
            return result;
        }

        /// <summary>
        /// Deletes the user associated with the user <see cref="Guid"/>.
        /// </summary>
        /// <param name="userId">user id to delete</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public async Task<Option<Failure>> DeleteUserAsync(Guid userId, CancellationToken token)
        {
            var row = await ctx.Users.FindAsync([userId], token);
            if (row is null)
                return Failure.NotFound;
            ctx.Users.Remove(row);
            var result = await ctx.TryToCommitChangesAsync(token);
            return result;
        }

        /// <summary>
        /// Checks if user can create new content.
        /// </summary>
        /// <param name="user">user identity to query</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>whether the user can create new content</returns>
        public async ValueTask<bool> DoesUserHaveCreatePermissionAsync(ClaimsPrincipal user, CancellationToken token)
            => user.GetRoles(RoleNamespace.Special)
                .Contains(TAG_SPECIAL_CREATE_POST);

        /// <summary>
        /// Checks if user can create new media.
        /// </summary>
        /// <param name="user">user identity to query</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>whether the user can create new content</returns>
        public async ValueTask<bool> DoesUserHaveCreateMediaPermissionAsync(ClaimsPrincipal user,
            CancellationToken token)
            => user.GetRoles(RoleNamespace.Special)
                .Contains(TAG_SPECIAL_CREATE_MEDIA);

        /// <summary>
        /// Fetches user max upload size.
        /// </summary>
        /// <param name="user">user identity to query</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>upload file limit</returns>
        public async ValueTask<int> GetUserMediaUploadSizeLimitAsync(ClaimsPrincipal user, CancellationToken token)
        {
            var s = user.GetRoles(RoleNamespace.Special)
                .FirstOrDefault(s => s.StartsWith(TAG_SPECIAL_BIG_UPLOAD))?[TAG_SPECIAL_BIG_UPLOAD.Length..];
            return s != null ? int.Parse(s) : 50 * (1024 * 1024);
        }
    }
}

[SuppressMessage("ReSharper", "InconsistentNaming")]
file static class RepositoryExtensionsHelpers
{
    extension(Request req)
    {
        internal async Task<Src.Db.User> ToDbRow(PasswordHasherRegistry passwordSvc)
            => new()
            {
                Email = req.Email,
                PassV2 = await passwordSvc.CreateHashString(req.Password)
            };
    }

    extension(Src.Db.User user)
    {
        internal Failure? CheckValidity(PasswordHasherRegistry passwordSvc)
        {
            if (user.Email.Length is < 1 or > USER_EMAIL_MAXLEN)
                return Failure.TooLong;
            if (user.PassV2.Length > USER_PASSV2_MAXLEN)
                throw new InvalidOperationException("Unexpected password hash length.");
            if (!passwordSvc.CanHandleHashString(user.PassV2))
                throw new InvalidOperationException("couldn't find hash handler");
            return null;
        }
    }

    private const int USER_EMAIL_MAXLEN = 256;
    private const int USER_PASSV2_MAXLEN = 256;
}
