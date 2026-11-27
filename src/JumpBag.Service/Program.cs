using JumpBag.Service;

// The JumpBag service (LocalSystem), installed with jumpbag setup --service. It hosts the watcher, which turns
// event log events into explained findings using the packs' rules. It only reads, and writes its findings.
var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = JumpBag.Core.Watcher.WatcherScan.ServiceName);
builder.Services.AddHostedService<Worker>();
builder.Build().Run();
