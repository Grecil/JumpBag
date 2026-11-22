using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

// The MCP server runs as the normal user and speaks MCP over stdio.
// In phase 1 every tool is read-only: nothing here changes the system.
var builder = Host.CreateApplicationBuilder(args);

// stdout carries the protocol, so logs go to stderr.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation { Name = "agent", Title = "Windows insight (read-only)", Version = version };
        options.ServerInstructions =
            "Read-only tools that describe this Windows PC: hardware, disk usage, startup, boot, memory, apps, services, " +
            "security, health and the network. None of them change anything; the network tools send test traffic only. " +
            "Results are JSON; personal names and paths are masked as <user> and <computer>, and Wi-Fi network names and " +
            "hardware addresses are never collected. Notes in each result say what was not available, often because " +
            "administrator rights are needed.";
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();
