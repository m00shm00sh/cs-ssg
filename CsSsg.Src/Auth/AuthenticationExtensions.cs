using System.Collections.Frozen;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Encodings.Web;

using CsSsg.Src.Db;
using CsSsg.Src.Post;
using CsSsg.Src.User;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using ZiggyCreatures.Caching.Fusion;
using PostRepositoryExtensions = CsSsg.Src.Post.RepositoryExtensions;

namespace CsSsg.Src.Auth;

internal static class AuthenticationExtensions
{
    // ReSharper disable once InconsistentNaming
    internal const string UID_CLAIM_NAME = JwtRegisteredClaimNames.Sub;

    internal const string AUTH_VERSION_CLAIM_NAME = "auth_v";
    
    private static readonly FrozenDictionary<RoleNamespace, string> TagMapF = new Dictionary<RoleNamespace, string>
    {
        { RoleNamespace.Search, "search" },
        { RoleNamespace.View, "read" },
        { RoleNamespace.Edit, "write" },
        { RoleNamespace.Special, "special" },
        { RoleNamespace.EditComment, "edit-comment" }
    }.ToFrozenDictionary();
    
    private static readonly FrozenDictionary<string, RoleNamespace> TagMapB =
        TagMapF.Select(kv => new KeyValuePair<string, RoleNamespace>(kv.Value, kv.Key)).ToFrozenDictionary();
    
    private static Claim[] EncodeRoles(params (RoleNamespace, string)[] roles)
        => EncodeRoles((IEnumerable<(RoleNamespace, string)>)roles);
    
    internal static Claim[] EncodeRoles(IEnumerable<(RoleNamespace, string)> roles)
        => roles.Select(kv => new Claim(TagMapF[kv.Item1], kv.Item2)).ToArray();

    private static IEnumerable<(RoleNamespace, string)> DecodeRoles(ClaimsPrincipal principal,
        params RoleNamespace[] filters)
    {
        Predicate<Claim> matcher = filters.Length != 0
            ? c => TagMapB.TryGetValue(c.Type, out var tag) && filters.Contains(tag)
            : c => TagMapB.ContainsKey(c.Type);
        return principal.FindAll(matcher)
            .Select(c => (TagMapB[c.Type], c.Value));
    }

    // the null user lacks a subject claim but has read:[public unlisted] search:public claims
    private static ClaimsPrincipal CreateNullUser()
    {
        Claim[] claims = EncodeRoles(
            (RoleNamespace.Search, PostRepositoryExtensions.TAG_PUBLIC),
            (RoleNamespace.View, PostRepositoryExtensions.TAG_PUBLIC),
            (RoleNamespace.View, PostRepositoryExtensions.TAG_UNLISTED)
        );
        return new ClaimsPrincipal([
            new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme),
            new ClaimsIdentity(claims, JwtBearerDefaults.AuthenticationScheme)
        ]);
    }

    internal static readonly ClaimsPrincipal NullUser = CreateNullUser();
    
    extension(ClaimsPrincipal? auth)
    {
        public bool TryGetUidAndSave(out Guid uid)
            => Guid.TryParse(auth?.FindFirstValue(UID_CLAIM_NAME), out uid);
        
        public Guid? TryGetUid()
        {
            if (auth.TryGetUidAndSave(out var uid))
                return uid;
            return null;
        }
        
        public Guid RequireUid()
            => auth?.TryGetUid()
               ?? throw new InvalidOperationException("valid uid not found (did you forget an authorization filter?)");
        
        public IEnumerable<(RoleNamespace, string)> GetRoles(params RoleNamespace[] filters)
            => auth != null ? DecodeRoles(auth, filters) : [];
        
        public IEnumerable<string> GetRoles(RoleNamespace filter)
            => auth != null ? DecodeRoles(auth, filter).Select(t => t.Item2) : [];

        public bool TryGetAuthVersion(out int version)
            => int.TryParse(auth?.FindFirstValue(AUTH_VERSION_CLAIM_NAME), out version);

        internal ClaimsPrincipal WithDifferentUserId(Guid newUid)
        {
            var identity = auth?.Identity as ClaimsIdentity;
            if (identity is null)
                throw new InvalidOperationException("auth?.Identity is not ClaimsIdentity");
            identity = identity.Clone();
            var uidClaim = identity.FindFirst(UID_CLAIM_NAME);
            if (uidClaim is null)
                throw new InvalidOperationException("missing UserId claim in identity");
            identity.RemoveClaim(uidClaim);
            identity.AddClaim(new Claim(uidClaim.Type, newUid.ToString()));
            return new ClaimsPrincipal(identity);
        }
    }

    extension(HttpContext ctx)
    {
        internal Task CreateSignedInUidCookie(User.RepositoryExtensions.UserClaims uc)
            => ctx.CreateSignedInUidCookie(uc.Id, uc.Roles, uc.PVer);
        
        public Task CreateSignedInUidCookie(Guid uid, IEnumerable<(RoleNamespace, string)> roles, int authVersion)
        {
            var auth = new ClaimsPrincipal(
                new ClaimsIdentity([
                    new Claim(UID_CLAIM_NAME, uid.ToString()),
                    new Claim(AUTH_VERSION_CLAIM_NAME, authVersion.ToString()),
                    ..EncodeRoles(roles)
                ], CookieAuthenticationDefaults.AuthenticationScheme)
            );
            return ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, auth);
        }
    }

    /// <summary>
    /// Verifies that the principal's embedded auth version matches the user's current database version.
    /// Principals from before versioning was introduced are rejected.
    /// </summary>
    internal static async Task<bool> IsAuthVersionCurrentAsync(ClaimsPrincipal? principal, IServiceProvider services,
        CancellationToken token)
    {
        if (!principal.TryGetUidAndSave(out var uid) || !principal.TryGetAuthVersion(out var version))
            return false;
        var cache = services.GetRequiredService<IFusionCache>();
        var db = services.GetRequiredService<AppDbContext>();
        return await UserSnapshotCache.GetPVerAsync(cache, db, uid, token) == version;
    }

    /// <summary>
    /// Content-access endpoints validate the auth version as part of their permission lookup, so the
    /// authentication handler can skip its own lookup for those requests.
    /// </summary>
    internal static bool ContentAccessValidatesAuthVersion(HttpContext http)
        => http.GetEndpoint()?.Metadata.GetMetadata<ContentAccessValidatesAuthVersionMetadata>() is not null;

    extension(WebApplicationBuilder builder)
    {
        // we need a no-op default authentication that short circuitedly fails when both cookies and jwt are registered
        public void AddDefaultForbid()
        {
            builder.Services.AddAuthentication(options =>
            {
                options.DefaultChallengeScheme = "forbidScheme";
                options.DefaultForbidScheme = "forbidScheme";
                options.AddScheme<DefaultAuthenticationHandler>("forbidScheme", "Handle forbidden");
            });
        }
    }
}

file class DefaultAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    [Obsolete("Obsolete")]
    public DefaultAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder, ISystemClock clock) 
        : base(options, logger, encoder, clock)
    { }
    
    // ReSharper disable once ConvertToPrimaryConstructor
    public DefaultAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, 
        UrlEncoder encoder) : base(options, logger, encoder)
    { }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        => AuthenticateResult.NoResult();
}