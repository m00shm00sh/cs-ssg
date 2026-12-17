using System.Security.Cryptography;
using System.Text;
using EntityFramework.Exceptions.Common;
using Microsoft.EntityFrameworkCore;
using Npgsql;

using CsSsg.Src.Db;
using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Db;

/// <summary>
/// Exercises the API-key identity and permit-policy schema through EF and direct SQL.
/// </summary>
public class ApiKeySchemaTests : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory;

    public ApiKeySchemaTests(PostgresFixture fixture)
    {
        _contextFactory = fixture.CreateContext;
    }

    [Fact]
    public async Task TestApiKeyAndPermits_RoundTripThroughEf()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var key = new ApiKey
        {
            UserId = user.Id,
            CreatedById = user.Id,
            Name = "bulk worker",
            KeyPrefix = "cssg_test",
            KeyHash = _hash("cssg_test_secret"),
            ExpiresAt = _unspecified(DateTime.UtcNow.AddDays(30))
        };
        db.ApiKeys.Add(key);
        await db.SaveChangesAsync(token);

        db.ApiKeyPermits.AddRange(
            new ApiKeyPermit
            {
                ApiKeyId = key.Id,
                Permit = "bulk-operations",
                PermitMode = ApiKeyPermitMode.Inherit,
                MaxBatchSize = 25
            },
            new ApiKeyPermit
            {
                ApiKeyId = key.Id,
                Permit = "view-posts",
                PermitMode = ApiKeyPermitMode.Limit,
                PermitLimit = 30,
                WindowSeconds = 60
            });
        await db.SaveChangesAsync(token);

        var loaded = await db.ApiKeys.AsNoTracking()
            .Include(k => k.Permits)
            .SingleAsync(k => k.Id == key.Id, token);

        Assert.Multiple(
            () => Assert.Equal('7', loaded.Id.ToString("N")[12]),
            () => Assert.Equal(user.Id, loaded.UserId),
            () => Assert.Equal(user.Id, loaded.CreatedById),
            () => Assert.Equal("bulk worker", loaded.Name),
            () => Assert.Equal("cssg_test", loaded.KeyPrefix),
            () => Assert.Equal(_hash("cssg_test_secret"), loaded.KeyHash),
            () => Assert.NotEqual(default, loaded.CreatedAt),
            () => Assert.NotEqual(default, loaded.UpdatedAt),
            () => Assert.NotNull(loaded.ExpiresAt),
            () => Assert.Null(loaded.RevokedAt),
            () => Assert.Null(loaded.LastUsedAt),
            () => Assert.Equal(2, loaded.Permits.Count),
            () => Assert.Contains(loaded.Permits, p =>
                p.Permit == "bulk-operations"
                && p.PermitMode == ApiKeyPermitMode.Inherit
                && p.PermitLimit is null
                && p.WindowSeconds is null
                && p.MaxBatchSize == 25),
            () => Assert.Contains(loaded.Permits, p =>
                p.Permit == "view-posts"
                && p.PermitMode == ApiKeyPermitMode.Limit
                && p.PermitLimit == 30
                && p.WindowSeconds == 60
                && p.MaxBatchSize is null));
    }

    [Fact]
    public async Task TestApiKeyHash_MustBeUnique()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var hash = _hash("duplicate");
        await _insertKeyAsync(db, user.Id, "first", hash, token);

        var exception = await Assert.ThrowsAsync<UniqueConstraintException>(
            async () => await _insertKeyAsync(db, user.Id, "second", hash, token));

        var postgres = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
    }

    [Fact]
    public async Task TestApiKeyHash_MustBe32Bytes()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);

        var exception = await Assert.ThrowsAsync<PostgresException>(
            async () => await _insertKeyAsync(db, user.Id, "short", new byte[31], token));

        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
    }

    [Fact]
    public async Task TestPermit_UniquePerApiKey()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var keyId = await _insertKeyAsync(db, user.Id, "key", _hash("permits"), token);
        await _insertPermitAsync(db, keyId, "bulk-operations", "inherit", token);

        var exception = await Assert.ThrowsAsync<UniqueConstraintException>(
            async () => await _insertPermitAsync(db, keyId, "bulk-operations", "inherit", token));

        var postgres = Assert.IsType<PostgresException>(exception.InnerException);
        Assert.Equal(PostgresErrorCodes.UniqueViolation, postgres.SqlState);
    }

    [Fact]
    public async Task TestPermit_ExplicitLimitRequiresPositiveValues()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var keyId = await _insertKeyAsync(db, user.Id, "key", _hash("limits"), token);

        var missingLimit = await Assert.ThrowsAsync<PostgresException>(
            async () => await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO api_key_permits
                     (api_key_id, permit, permit_mode, permit_limit, window_seconds)
                 VALUES ({keyId}, 'bulk-operations', 'limit', NULL, 60)
                 """, token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, missingLimit.SqlState);

        var zeroLimit = await Assert.ThrowsAsync<PostgresException>(
            async () => await _insertPermitAsync(db, keyId, "zero-limit", "limit", token,
                permitLimit: 0, windowSeconds: 60));
        Assert.Equal(PostgresErrorCodes.CheckViolation, zeroLimit.SqlState);

        var inheritWithLimit = await Assert.ThrowsAsync<PostgresException>(
            async () => await _insertPermitAsync(db, keyId, "inherit-with-limit", "inherit", token,
                permitLimit: 1));
        Assert.Equal(PostgresErrorCodes.CheckViolation, inheritWithLimit.SqlState);
    }

    [Theory]
    [InlineData("Bulk-Operations")]
    [InlineData(" bulk-operations")]
    [InlineData("bulk-operations ")]
    [InlineData("bulk_operations")]
    [InlineData("bulk operations")]
    public async Task TestPermit_MustBeCanonical(string permit)
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var keyId = await _insertKeyAsync(db, user.Id, "key", _hash(permit), token);

        var exception = await Assert.ThrowsAsync<PostgresException>(
            async () => await _insertPermitAsync(db, keyId, permit, "inherit", token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
    }

    [Fact]
    public async Task TestPermit_ExistingRowsAreImmutable()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var keyId = await _insertKeyAsync(db, user.Id, "key", _hash("immutable"), token);
        await _insertPermitAsync(db, keyId, "bulk-operations", "inherit", token);

        var exception = await Assert.ThrowsAsync<PostgresException>(
            async () => await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE api_key_permits
                 SET max_batch_size = 10
                 WHERE api_key_id = {keyId} AND permit = 'bulk-operations'
                 """, token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
    }

    [Fact]
    public async Task TestRevokingPermit_DeletesGrantsAndBlocksReissue()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var keyId = await _insertKeyAsync(db, user.Id, "key", _hash("revoked"), token);
        await _insertPermitAsync(db, keyId, "retired-bucket", "inherit", token);

        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO api_key_permit_revocations (permit)
             VALUES ('retired-bucket')
             """, token);

        Assert.False(await db.ApiKeyPermits.AnyAsync(
            permit => permit.ApiKeyId == keyId && permit.Permit == "retired-bucket", token));

        var reissue = await Assert.ThrowsAsync<PostgresException>(
            async () => await _insertPermitAsync(db, keyId, "retired-bucket", "inherit", token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, reissue.SqlState);
    }

    [Fact]
    public async Task TestPermitRevocation_IsImmutable()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;

        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO api_key_permit_revocations (permit)
             VALUES ('immutable-revocation')
             """, token);

        var update = await Assert.ThrowsAsync<PostgresException>(
            async () => await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE api_key_permit_revocations
                 SET revoked_at = '2000-01-01'
                 WHERE permit = 'immutable-revocation'
                 """, token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, update.SqlState);

        var delete = await Assert.ThrowsAsync<PostgresException>(
            async () => await db.Database.ExecuteSqlAsync(
                $"""
                 DELETE FROM api_key_permit_revocations
                 WHERE permit = 'immutable-revocation'
                 """, token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, delete.SqlState);
    }

    [Fact]
    public async Task TestDeletingUser_CascadesApiKeysAndPermits()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var keyId = await _insertKeyAsync(db, user.Id, "key", _hash("cascade"), token);
        await _insertPermitAsync(db, keyId, "bulk-operations", "inherit", token);

        await db.Database.ExecuteSqlAsync($"DELETE FROM users WHERE id = {user.Id}", token);

        Assert.False(await db.ApiKeys.AnyAsync(k => k.Id == keyId, token));
        Assert.False(await db.ApiKeyPermits.AnyAsync(p => p.ApiKeyId == keyId, token));
    }

    [Fact]
    public async Task TestUpdatingApiKey_RefreshesUpdatedAt()
    {
        await using var db = _contextFactory();
        var token = TestContext.Current.CancellationToken;
        var user = await _createUserAsync(db, token);
        var keyId = await _insertKeyAsync(db, user.Id, "key", _hash("timestamp"), token);

        await db.Database.ExecuteSqlAsync(
            $"UPDATE api_keys SET name = 'renamed', updated_at = '2000-01-01' WHERE id = {keyId}", token);

        var updatedAt = await db.ApiKeys.AsNoTracking()
            .Where(k => k.Id == keyId)
            .Select(k => k.UpdatedAt)
            .SingleAsync(token);
        Assert.True(updatedAt > new DateTime(2000, 1, 2));
    }

    private static async Task<CsSsg.Src.Db.User> _createUserAsync(AppDbContext db, CancellationToken token)
    {
        var user = new CsSsg.Src.Db.User
        {
            Email = $"{Guid.CreateVersion7():N}@api-key.test",
            PassV2 = ""
        };
        db.Users.Add(user);
        await db.SaveChangesAsync(token);
        return user;
    }

    private static async Task<Guid> _insertKeyAsync(AppDbContext db, Guid userId, string name, byte[] hash,
        CancellationToken token)
    {
        var keyId = Guid.CreateVersion7();
        await db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO api_keys (id, user_id, name, key_prefix, key_hash)
             VALUES ({keyId}, {userId}, {name}, 'cssg_test', {hash})
             """, token);
        return keyId;
    }

    private static Task _insertPermitAsync(AppDbContext db, Guid keyId, string permit, string mode,
        CancellationToken token, int? permitLimit = null, int? windowSeconds = null)
        => db.Database.ExecuteSqlAsync(
            $"""
             INSERT INTO api_key_permits
                 (api_key_id, permit, permit_mode, permit_limit, window_seconds)
             VALUES ({keyId}, {permit}, {mode}::api_key_permit_mode, {permitLimit}, {windowSeconds})
             """, token);

    private static byte[] _hash(string value)
        => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static DateTime _unspecified(DateTime value)
        => DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
}
