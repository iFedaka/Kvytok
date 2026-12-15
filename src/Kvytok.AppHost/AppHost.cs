using Azure.Provisioning.ServiceBus;

var builder = DistributedApplication.CreateBuilder(args);

var environment = builder.AddAzureContainerAppEnvironment("aspire-env")
    .WithDashboard(false);

// Traces, metrics and logs from every service. Locally Aspire provisions it with a workspace of its
// own; in Azure it shares the environment's, which is one fewer workspace to purge on teardown.
var insights = builder.AddAzureApplicationInsights("insights")
    .RequiringEntraId();
if (builder.ExecutionContext.IsPublishMode)
{
    insights.WithLogAnalyticsWorkspace(environment.GetOutput("AZURE_LOG_ANALYTICS_WORKSPACE_ID"));
}

// Reservations per minute, latency and errors, read from whichever Application Insights this run has
builder.AddBicepTemplate("dashboard", "dashboard.bicep")
    .WithParameter("insightsId", insights.GetOutput("id"));

var sql = builder
    .AddAzureSqlServer("sql")
    .RunAsContainer();
var db  = sql.AddDatabase("kvytok");

// Applies EF Core migrations and exits. Locally Aspire runs it first, because of WaitForCompletion
// below. In Azure it is a Container Apps job that nothing waits for: the apps start when deployed,
// and what orders the migration is the azd postdeploy hook (scripts/run-migrations), which starts
// the job and fails the deploy if it fails. See docs/deploy.md, "Database roles".
var migrator = builder
    .AddProject<Projects.Kvytok_MigrationService>("migrator")
    .WithReference(db)
    .SendsTelemetryTo(insights)
    .WaitFor(db)
    .PublishAsAzureContainerAppJob();

var serviceBus = builder.AddAzureServiceBus("messaging");
var reservationsQueue = serviceBus.AddServiceBusQueue("reservations");

// Shared secret the platform's probes send to /health and /alive; generated once, then kept in the azd environment
var healthProbeKey = builder.AddParameter(
    "health-probe-key", new GenerateParameterDefault { MinLength = 32, Special = false }, secret: true, persist: true);

var api = builder
    .AddProject<Projects.Kvytok_Api>("api")
    .WithReference(db)
    .WithReference(reservationsQueue)
    // Aspire grants Data Owner by default. The Api only publishes, and publishing is Send.
    .WithRoleAssignments(serviceBus, ServiceBusBuiltInRole.AzureServiceBusDataSender)
    .SendsTelemetryTo(insights)
    // Orders startup locally only; in Azure the postdeploy hook runs the migrator, after the apps are up
    .WaitForCompletion(migrator)
    // This is the demo environment: nobody watches a screen for ten minutes.
    // The Api's own default is the ten minutes the README describes.
    .WithEnvironment("Reservation__HoldFor", "00:00:30")
    // Must stay well under the hold: a lost publish stays lost this long plus one drain
    .WithEnvironment("Outbox__Lease", "00:00:05")
    .WithUrlForEndpoint("https", _ => new() { Url = "/scalar", DisplayText = "Scalar" })
    .WithExternalHttpEndpoints()
    .PublishAsAzureContainerApp((infra, app) =>
    {
        app.Template.Scale.MinReplicas = 0;
        app.Template.Scale.MaxReplicas = 3;
        app.ExposeHealthChecksToProbes(infra, healthProbeKey);
    });
var worker = builder
    .AddProject<Projects.Kvytok_Worker>("worker")
    .WithReference(db)
    .WithReference(reservationsQueue)
    // Receive for the processor and the queue-length scale rule, Send for the delayed copies it
    // schedules back onto the queue. Nothing here manages the namespace, so no Data Owner.
    .WithRoleAssignments(serviceBus,
        ServiceBusBuiltInRole.AzureServiceBusDataReceiver, ServiceBusBuiltInRole.AzureServiceBusDataSender)
    .SendsTelemetryTo(insights)
    // Orders startup locally only; see the note on the Api
    .WaitForCompletion(migrator)
    .PublishAsAzureContainerApp((infra, app) =>
    {
        app.Template.Scale.MinReplicas = 0;
        app.Template.Scale.MaxReplicas = 1;
        app.ScaleOnQueue(infra, reservationsQueue);
    });

migrator.NarrowsToReadWrite(api, worker);

// Locally the services reach Azure as the developer (az or azd login). Managed identity
// exists only in Azure, and probing for it on a laptop can hang for minutes.
if (builder.ExecutionContext.IsRunMode)
{
    migrator.WithEnvironment("AZURE_TOKEN_CREDENTIALS", "dev");
    api.WithEnvironment("AZURE_TOKEN_CREDENTIALS", "dev");
    worker.WithEnvironment("AZURE_TOKEN_CREDENTIALS", "dev");
}

builder.Build().Run();
