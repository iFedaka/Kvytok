using Kvytok.Domain;
using Kvytok.MigrationService;
using Microsoft.EntityFrameworkCore;

var builder = Host.CreateApplicationBuilder(args);
builder.AddServiceDefaults();
builder.AddSqlServerDbContext<KvytokDbContext>("kvytok",
    configureDbContextOptions: o => o.AddKvytokInterceptors());

// Set by the AppHost in Azure only; see DatabaseRoles there
var readWriteUsers = builder.Configuration.GetSection("Database:ReadWriteUsers").Get<string[]>() ?? [];

// Also set by the AppHost in Azure only. Checked before any work: a run that was told to narrow
// and was given nobody is a misconfigured deploy, not a successful one.
ReadWriteRoles.RequireUsers(readWriteUsers, builder.Configuration.GetValue<bool>("Database:NarrowingRequired"));

using var host = builder.Build();

IReadOnlyList<RoleMembership> memberships = [];

// Started so telemetry is exported, then stopped so the process exits and dependents can proceed
await host.StartAsync();
await using (var scope = host.Services.CreateAsyncScope())
{
    var db = scope.ServiceProvider.GetRequiredService<KvytokDbContext>();
    await db.Database.MigrateAsync();

    foreach (var user in readWriteUsers)
    {
        await ReadWriteRoles.NarrowAsync(db, user);
    }

    // Read back from the database rather than trusted from the statements above. Logged as well,
    // because nobody but Aspire's SQL admin identity can sign in to look.
    memberships = await ReadWriteRoles.MembershipsAsync(db);
    host.Services.GetRequiredService<ILogger<Program>>().LogInformation(
        "Database role members: {Memberships}",
        string.Join("; ", memberships.OrderBy(x => x.Member).ThenBy(x => x.Role).Select(x => $"{x.Member} in {x.Role}")));
}
await host.StopAsync();

// Fail closed: a run that leaves the Api or Worker as db_owner must fail the job, and so the
// postdeploy hook and the deploy. After StopAsync so the telemetry is exported first.
ReadWriteRoles.ThrowIfStillOwners(memberships, readWriteUsers);
