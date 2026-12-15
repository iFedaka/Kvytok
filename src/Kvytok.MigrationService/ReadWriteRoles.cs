using Microsoft.EntityFrameworkCore;

namespace Kvytok.MigrationService;

public sealed record RoleMembership(string Member, string Role);

/// <summary>
/// Takes the database users Aspire made db_owner back to reading and writing rows, then checks the
/// result against the database. Public so the integration tests can run it against SQL Server.
/// </summary>
public static class ReadWriteRoles
{
    /// <summary>
    /// Aspire's role script makes the user db_owner whenever it runs; this takes it back to reading and
    /// writing rows, in one transaction, so a failure leaves the user in db_owner and the next run tries
    /// again, never in all three roles. The narrower roles are added before db_owner is dropped. Each
    /// step checks membership first, so a re-run is a no-op. A missing user fails the run: the name is
    /// wrong, and carrying on would leave whoever it should have been still db_owner.
    /// </summary>
    public static Task NarrowAsync(DbContext db, string user, CancellationToken cancellationToken = default) =>
        db.Database.ExecuteSqlAsync($"""
            DECLARE @user SYSNAME = {user};
            DECLARE @id INT = DATABASE_PRINCIPAL_ID(@user);
            IF @id IS NULL
                THROW 50000, 'No database user to narrow; see Database:ReadWriteUsers', 1;

            DECLARE @sql NVARCHAR(MAX);

            SET XACT_ABORT ON;
            BEGIN TRANSACTION;

            IF NOT EXISTS (SELECT 1 FROM sys.database_role_members WHERE member_principal_id = @id AND role_principal_id = DATABASE_PRINCIPAL_ID(N'db_datareader'))
            BEGIN
                SET @sql = N'ALTER ROLE db_datareader ADD MEMBER ' + QUOTENAME(@user);
                EXEC (@sql);
            END

            IF NOT EXISTS (SELECT 1 FROM sys.database_role_members WHERE member_principal_id = @id AND role_principal_id = DATABASE_PRINCIPAL_ID(N'db_datawriter'))
            BEGIN
                SET @sql = N'ALTER ROLE db_datawriter ADD MEMBER ' + QUOTENAME(@user);
                EXEC (@sql);
            END

            IF EXISTS (SELECT 1 FROM sys.database_role_members WHERE member_principal_id = @id AND role_principal_id = DATABASE_PRINCIPAL_ID(N'db_owner'))
            BEGIN
                SET @sql = N'ALTER ROLE db_owner DROP MEMBER ' + QUOTENAME(@user);
                EXEC (@sql);
            END

            COMMIT TRANSACTION;
            """, cancellationToken);

    /// <summary>
    /// Every database user and the role it is in, read from the database. Not filtered by user type:
    /// Aspire's users are external (Entra) ones, but the check must not depend on that.
    /// </summary>
    public static async Task<IReadOnlyList<RoleMembership>> MembershipsAsync(
        DbContext db, CancellationToken cancellationToken = default) =>
        await db.Database.SqlQuery<RoleMembership>($"""
            SELECT m.name AS Member, r.name AS Role
            FROM sys.database_role_members rm
            JOIN sys.database_principals r ON r.principal_id = rm.role_principal_id
            JOIN sys.database_principals m ON m.principal_id = rm.member_principal_id
            """).ToListAsync(cancellationToken);

    /// <summary>
    /// Throws if narrowing is <paramref name="required"/> (the AppHost sets it in Azure) but no users
    /// were configured. An empty list narrows nobody and finds nobody in db_owner, so without this the
    /// run would succeed having done nothing.
    /// </summary>
    public static void RequireUsers(IReadOnlyCollection<string> users, bool required)
    {
        if (required && !users.Any(u => !string.IsNullOrWhiteSpace(u)))
        {
            throw new InvalidOperationException(
                "Narrowing is required but Database:ReadWriteUsers is empty, so the Api and Worker would stay db_owner.");
        }
    }

    /// <summary>
    /// Fails closed: throws if any of <paramref name="users"/> is still in db_owner in
    /// <paramref name="memberships"/>, which came from the database, whatever the statements
    /// before it reported.
    /// </summary>
    public static void ThrowIfStillOwners(IEnumerable<RoleMembership> memberships, IEnumerable<string> users)
    {
        var configured = users.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stillOwners = memberships
            .Where(x => x.Role == "db_owner" && configured.Contains(x.Member))
            .Select(x => x.Member)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (stillOwners.Count > 0)
        {
            throw new InvalidOperationException(
                $"Still db_owner after narrowing: {string.Join(", ", stillOwners)}. The deploy has not reached its intended permissions.");
        }
    }
}
