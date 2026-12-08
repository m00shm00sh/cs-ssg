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
    internal record UserClaims(Guid Id, List<Role> Roles, int PVer = 1);

    internal const string TAG_SPECIAL_CREATE_POST = "create-post";
    internal const string TAG_SPECIAL_CREATE_MEDIA = "create-media";

    internal const string TAG_SPECIAL_BIG_UPLOAD = "big-upload/";

    internal const string TAG_ADMIN_CONTENT = "admin-content";
    internal const string TAG_ADMIN_USERS = "admin-users";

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
            row.PVer = 1;
            await ctx.Users.AddAsync(row, token);
            var result = await ctx.TryToCommitChangesAsync(token);
            var claims = new UserClaims(row.Id, row.Tags.Select(r => (r.Namespace, r.Tag)).ToList(), row.PVer);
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
                    u.PassV2,
                    u.PVer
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
            return new UserClaims(row.Id, roles, row.PVer);
        }

        /// <summary>
        /// Finds a <see cref="UserEntry"/> for a given email, if one exists.
        /// </summary>
        /// <param name="email">user email to query</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>the <see cref="UserEntry"/>, if one exists, otherwise <c>None</c></returns>
        public async Task<Option<UserEntry>> FindEntryForUserByEmailAsync(string email, CancellationToken token)
        {
            var row = await ctx.Users
                .Include(u => u.Tags)
                .FirstOrDefaultAsync(u => u.Email == email, token);
            return row is null ? Option<UserEntry>.None : Option<UserEntry>.Some(_toUserEntry(row));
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
            return row is null ? Option<UserEntry>.None : Option<UserEntry>.Some(_toUserEntry(row));
        }

        /// <summary>
        /// Replaces all roles of a user. This is the lower-level operation used by the public role update
        /// and by out-of-band grants. Setting the existing role set is a no-op and does not bump pver.
        /// </summary>
        /// <param name="userId">user id whose roles will be replaced</param>
        /// <param name="roles">complete desired role set</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public async Task<Option<Failure>> SetUserRolesAsync(Guid userId, IReadOnlyCollection<Role> roles,
            CancellationToken token)
        {
            var row = await ctx.Users
                .Include(u => u.Tags)
                .FirstOrDefaultAsync(u => u.Id == userId, token);
            if (row is null)
                return Failure.NotFound;

            var desired = roles.Select(RoleTokens.Normalize).Distinct().ToHashSet();
            var existing = row.Tags
                .Select(Role (r) => (r.Namespace, r.Tag))
                .ToHashSet();

            var toRemove = row.Tags
                .Where(t => !desired.Contains((t.Namespace, t.Tag)))
                .ToList();
            var toAdd = desired.Where(role => !existing.Contains(role)).ToList();
            if (toRemove.Count == 0 && toAdd.Count == 0)
                return Option<Failure>.None;

            ctx.UserRoles.RemoveRange(toRemove);
            foreach (var role in toAdd)
                row.Tags.Add(new UserRole
                {
                    Namespace = role.Item1,
                    Tag = role.Item2
                });

            row.PVer += 1;
            return await ctx.TryToCommitChangesAsync(token);
        }

        /// <summary>
        /// Replaces the non-admin roles of a user. Admin roles are managed separately and are preserved.
        /// </summary>
        /// <param name="targetEmail">email of the user whose roles will be replaced</param>
        /// <param name="desiredRoles">new non-admin roles</param>
        /// <param name="token">async cancellation token</param>
        /// <returns>a <see cref="Failure"/>, if any occurred, otherwise <c>None</c></returns>
        public async Task<Option<Failure>> ReplaceUserRolesAsync(string targetEmail,
            IReadOnlyCollection<Role> desiredRoles, CancellationToken token)
        {
            var row = await ctx.Users
                .Include(u => u.Tags)
                .FirstOrDefaultAsync(u => u.Email == targetEmail, token);
            if (row is null)
                return Failure.NotFound;

            var finalRoles = row.Tags
                .Where(t => IsAdminRole((t.Namespace, t.Tag)))
                .Select(Role (t) => (t.Namespace, t.Tag))
                .Concat(desiredRoles
                    .Select(RoleTokens.Normalize)
                    .Where(role => !IsAdminRole(role)))
                .ToHashSet();
            return await ctx.SetUserRolesAsync(row.Id, finalRoles, token);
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

    extension(ClaimsPrincipal user)
    {
        /// <summary>
        /// Checks whether the user may act as the owner of any post or medium.
        /// </summary>
        public bool HasAdminContentPermission()
            => user.GetRoles(RoleNamespace.Special).Contains(TAG_ADMIN_CONTENT);

        /// <summary>
        /// Checks whether the user may change roles of or delete other users.
        /// </summary>
        public bool HasAdminUsersPermission()
            => user.GetRoles(RoleNamespace.Special).Contains(TAG_ADMIN_USERS);
    }

    internal static bool IsAdminRole(Role role)
        => role.Item1 == RoleNamespace.Special
           && role.Item2 is TAG_ADMIN_CONTENT or TAG_ADMIN_USERS;

    private static UserEntry _toUserEntry(Src.Db.User user)
        => new()
        {
            Email = user.Email,
            Roles = user.Tags.Select(Role (r) => (r.Namespace, r.Tag)).ToList(),
            CreatedAt = user.CreatedAt,
            UpdatedAt = user.UpdatedAt
        };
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
