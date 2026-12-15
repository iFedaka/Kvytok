using Kvytok.MigrationService;
using Microsoft.EntityFrameworkCore;

namespace Kvytok.Worker.IntegrationTests;

/// <summary>
/// The narrowing and the check after it, against SQL Server in a container. Aspire's users are
/// Entra ones, which a container cannot have; plain users WITHOUT LOGIN are in the same
/// sys.database_role_members, so the logic under test is the same.
/// </summary>
public sealed class ReadWriteRolesTests(DatabaseFixture database)
{
    [Fact]
    public async Task Check_Throws_When_A_Configured_User_Is_Still_Db_Owner()
    {
        await using var db = database.CreateDb();
        var (api, worker) = await CreateUsersAsync(db, "db_owner", "db_owner");

        // Not narrowed: this is the state a failed or skipped narrowing leaves behind
        var memberships = await ReadWriteRoles.MembershipsAsync(db, TestContext.Current.CancellationToken);

        var ex = Assert.Throws<InvalidOperationException>(() => ReadWriteRoles.ThrowIfStillOwners(memberships, [api, worker]));
        Assert.Contains(api, ex.Message);
        Assert.Contains(worker, ex.Message);
    }

    [Fact]
    public async Task Check_Names_Only_The_User_That_Is_Still_Db_Owner()
    {
        await using var db = database.CreateDb();
        var (api, worker) = await CreateUsersAsync(db, "db_owner", "db_datareader");

        var memberships = await ReadWriteRoles.MembershipsAsync(db, TestContext.Current.CancellationToken);

        var ex = Assert.Throws<InvalidOperationException>(() => ReadWriteRoles.ThrowIfStillOwners(memberships, [api, worker]));
        Assert.Contains(api, ex.Message);
        Assert.DoesNotContain(worker, ex.Message);
    }

    [Fact]
    public async Task Check_Ignores_Db_Owners_It_Was_Not_Told_About()
    {
        // The migrator is db_owner by design and is not in the list
        await using var db = database.CreateDb();
        var (owner, narrowed) = await CreateUsersAsync(db, "db_owner", "db_datareader");

        var memberships = await ReadWriteRoles.MembershipsAsync(db, TestContext.Current.CancellationToken);

        ReadWriteRoles.ThrowIfStillOwners(memberships, [narrowed]);
        Assert.Contains(memberships, m => m.Member == owner && m.Role == "db_owner");
    }

    [Fact]
    public async Task Narrowing_Leaves_Reading_And_Writing_Only_And_The_Check_Passes()
    {
        await using var db = database.CreateDb();
        var (api, worker) = await CreateUsersAsync(db, "db_owner", "db_owner");

        await ReadWriteRoles.NarrowAsync(db, api, TestContext.Current.CancellationToken);
        await ReadWriteRoles.NarrowAsync(db, worker, TestContext.Current.CancellationToken);
        var memberships = await ReadWriteRoles.MembershipsAsync(db, TestContext.Current.CancellationToken);

        ReadWriteRoles.ThrowIfStillOwners(memberships, [api, worker]);
        foreach (var user in new[] { api, worker })
        {
            Assert.Equal(
                ["db_datareader", "db_datawriter"],
                memberships.Where(m => m.Member == user).Select(m => m.Role).Order().ToArray());
        }
    }

    [Fact]
    public async Task Narrowing_Twice_Changes_Nothing()
    {
        await using var db = database.CreateDb();
        var (api, _) = await CreateUsersAsync(db, "db_owner", "db_datareader");

        await ReadWriteRoles.NarrowAsync(db, api, TestContext.Current.CancellationToken);
        await ReadWriteRoles.NarrowAsync(db, api, TestContext.Current.CancellationToken);

        var roles = (await ReadWriteRoles.MembershipsAsync(db, TestContext.Current.CancellationToken)).Where(m => m.Member == api).Select(m => m.Role).Order();
        Assert.Equal(["db_datareader", "db_datawriter"], roles.ToArray());
    }

    [Fact]
    public async Task Narrowing_A_User_That_Does_Not_Exist_Fails()
    {
        await using var db = database.CreateDb();

        await Assert.ThrowsAnyAsync<Exception>(() => ReadWriteRoles.NarrowAsync(db, $"no_such_user_{Guid.NewGuid():N}", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData]
    [InlineData("")]
    [InlineData("  ", "")]
    public void Required_Narrowing_With_No_Users_Throws(params string[] users)
    {
        // The route the other checks cannot see: nobody to narrow, nobody found in db_owner
        Assert.Throws<InvalidOperationException>(() => ReadWriteRoles.RequireUsers(users, required: true));
    }

    [Fact]
    public void Required_Narrowing_With_A_User_Passes()
    {
        ReadWriteRoles.RequireUsers(["api_user"], required: true);
    }

    [Fact]
    public void Narrowing_That_Is_Not_Required_Accepts_No_Users()
    {
        // Locally the AppHost configures none, and the migrator must still run
        ReadWriteRoles.RequireUsers([], required: false);
    }

    // Names are unique per test: the database is shared for the whole run
    private static async Task<(string First, string Second)> CreateUsersAsync(DbContext db, string firstRole, string secondRole)
    {
        var first = $"api_{Guid.NewGuid():N}";
        var second = $"worker_{Guid.NewGuid():N}";
        foreach (var (user, role) in new[] { (first, firstRole), (second, secondRole) })
        {
            // Test-generated identifiers, so building the statement by hand is safe here
#pragma warning disable EF1002
            await db.Database.ExecuteSqlRawAsync($"CREATE USER [{user}] WITHOUT LOGIN; ALTER ROLE {role} ADD MEMBER [{user}];", TestContext.Current.CancellationToken);
#pragma warning restore EF1002
        }

        return (first, second);
    }
}
