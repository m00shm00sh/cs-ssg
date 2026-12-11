using Microsoft.EntityFrameworkCore;
using Npgsql;

using CsSsg.Src.Db;
using CsSsg.Test.Fixtures;

namespace CsSsg.Test.Db;

/// <summary>
/// Exercises user-role revision history for direct SQL writes, including the admin captured from the
/// transaction-local actor setting.
/// </summary>
public class UserRoleHistoryTests : IClassFixture<PostgresFixture>
{
    private readonly Func<AppDbContext> _contextFactory;

    public UserRoleHistoryTests(PostgresFixture fixture)
    {
        _contextFactory = fixture.CreateContext;
    }

    [Fact]
    public async Task TestDirectUserRoleWrites_RecordConsolidatedHistoryWithActor()
    {
        await using var db = _contextFactory();
        var adminId = Guid.CreateVersion7();
        var otherAdminId = Guid.CreateVersion7();
        var targetId = Guid.CreateVersion7();
        await _createUserAsync(db, adminId);
        await _createUserAsync(db, otherAdminId);
        await _createUserAsync(db, targetId);

        await _executeAsActorAsync(db, adminId,
            $"""
             INSERT INTO user_roles (user_id, namespace, tag)
             VALUES ({targetId}, 'view', 'alpha'), ({targetId}, 'edit', 'beta')
             """);

        var insertHistory = await _latestHistoryAsync(db, targetId);
        Assert.Multiple(
            () => Assert.Equal(adminId, insertHistory.AuthorId),
            () => Assert.Equal(2, insertHistory.RevisionNumber),
            () => Assert.Equal(
                [(TagHistoryItemType.Add, RoleNamespace.View, "alpha"),
                 (TagHistoryItemType.Add, RoleNamespace.Edit, "beta")],
                insertHistory.Items));

        await _executeAsActorAsync(db, otherAdminId,
            $"""
             UPDATE user_roles SET tag = 'gamma'
             WHERE user_id = {targetId} AND namespace = 'edit' AND tag = 'beta'
             """);

        var updateHistory = await _latestHistoryAsync(db, targetId);
        Assert.Multiple(
            () => Assert.Equal(otherAdminId, updateHistory.AuthorId),
            () => Assert.Equal(3, updateHistory.RevisionNumber),
            () => Assert.Equal(
                [(TagHistoryItemType.Add, RoleNamespace.Edit, "gamma"),
                 (TagHistoryItemType.Del, RoleNamespace.Edit, "beta")],
                updateHistory.Items));

        await _executeAsActorAsync(db, adminId,
            $"DELETE FROM user_roles WHERE user_id = {targetId} AND namespace = 'view'");

        var deleteHistory = await _latestHistoryAsync(db, targetId);
        Assert.Multiple(
            () => Assert.Equal(adminId, deleteHistory.AuthorId),
            () => Assert.Equal(4, deleteHistory.RevisionNumber),
            () => Assert.Equal(
                [(TagHistoryItemType.Del, RoleNamespace.View, "alpha")],
                deleteHistory.Items));
    }

    [Fact]
    public async Task TestDirectUserRoleParentChanges_AreRejected()
    {
        await using var db = _contextFactory();
        var userId = Guid.CreateVersion7();
        var otherUserId = Guid.CreateVersion7();
        await _createUserAsync(db, userId);
        await _createUserAsync(db, otherUserId);
        await db.Database.ExecuteSqlAsync(
            $"INSERT INTO user_roles (user_id, namespace, tag) VALUES ({userId}, 'view', 'move')",
            TestContext.Current.CancellationToken);

        var exception = await Assert.ThrowsAsync<PostgresException>(
            async () => await db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE user_roles SET user_id = {otherUserId}
                 WHERE user_id = {userId} AND namespace = 'view' AND tag = 'move'
                 """,
                TestContext.Current.CancellationToken));
        Assert.Equal(PostgresErrorCodes.CheckViolation, exception.SqlState);
    }

    private static async Task _executeAsActorAsync(AppDbContext db, Guid actorId, FormattableString sql)
    {
        await using var tx = await db.Database.BeginTransactionAsync(TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(
            $"SELECT set_config('cs_sg.actor_id', {actorId.ToString()}, true)",
            TestContext.Current.CancellationToken);
        await db.Database.ExecuteSqlAsync(sql, TestContext.Current.CancellationToken);
        await tx.CommitAsync(TestContext.Current.CancellationToken);
    }

    private static Task _createUserAsync(AppDbContext db, Guid userId)
    {
        var email = $"{userId:N}@role-history.test";
        return db.Database.ExecuteSqlAsync(
            $"INSERT INTO users (id, email, pass_v2) VALUES ({userId}, {email}, '')",
            TestContext.Current.CancellationToken);
    }

    private static async Task<(Guid? AuthorId, int RevisionNumber,
        List<(TagHistoryItemType, RoleNamespace, string)> Items)> _latestHistoryAsync(
        AppDbContext db, Guid userId)
    {
        var history = await db.UserRoleHistories.AsNoTracking()
            .Where(h => h.UserId == userId)
            .OrderByDescending(h => h.RevisionNumber)
            .Select(h => new
            {
                h.AuthorId,
                h.RevisionNumber,
                Items = h.Items
                    .OrderBy(i => i.Type)
                    .ThenBy(i => i.Namespace)
                    .ThenBy(i => i.Tag)
                    .Select(i => new { i.Type, i.Namespace, i.Tag })
                    .ToList()
            })
            .FirstAsync(TestContext.Current.CancellationToken);
        return (history.AuthorId, history.RevisionNumber,
            history.Items.Select(i => (i.Type, i.Namespace, i.Tag)).ToList());
    }
}
