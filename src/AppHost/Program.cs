var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres")
    .WithDataVolume("agentic-household-pgdata");

var coreDb = postgres.AddDatabase("coredb");
var financeDb = postgres.AddDatabase("financedb");

var messaging = builder.AddRabbitMQ("messaging")
    .WithManagementPlugin();

var coreHost = builder.AddDotnetProject("core-host", "../Modules/Core/Core.Host/Core.Host.csproj")
    .WithReference(coreDb)
    .WaitFor(coreDb)
    .WithReference(messaging)
    .WaitFor(messaging);

var financeHost = builder.AddDotnetProject("finance-host", "../Modules/Finance/Finance.Host/Finance.Host.csproj")
    .WithReference(financeDb)
    .WaitFor(financeDb)
    .WithReference(messaging)
    .WaitFor(messaging);

builder.AddDotnetProject("gateway", "../Gateway/Gateway.csproj")
    .WithReference(coreHost)
    .WaitFor(coreHost)
    .WithReference(financeHost)
    .WaitFor(financeHost)
    .WithExternalHttpEndpoints();

builder.Build().Run();
