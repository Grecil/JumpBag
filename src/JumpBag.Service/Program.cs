using JumpBag.Service;

// The JumpBag service (LocalSystem), installed with skill/install.ps1 -Service. It hosts the watcher,
// which turns event log events into explained findings using the packs' rules, and the action server,
// which makes changes that need administrator rights once a person approves them at the desktop.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = JumpBag.Core.Watcher.WatcherScan.ServiceName);
builder.Services.AddHostedService<Worker>();
builder.Services.AddHostedService<ActionServer>();
builder.Build().Run();
