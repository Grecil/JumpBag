using Agent.Service;

// The watcher: a Windows service (LocalSystem) that turns event log events into explained findings
// using the packs' rules. Installed with skill/install.ps1 -Service.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = Agent.Core.Watcher.WatcherScan.ServiceName);
builder.Services.AddHostedService<Worker>();
builder.Build().Run();
