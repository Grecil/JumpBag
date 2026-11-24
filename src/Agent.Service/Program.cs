using Agent.Service;

// The elevated Windows service. In phase 0 it only proves the service host builds and runs.
// The transaction engine arrives in phase 2; collectors and the rules engine in phase 9.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = "AgentService");
builder.Services.AddHostedService<Worker>();
builder.Build().Run();
