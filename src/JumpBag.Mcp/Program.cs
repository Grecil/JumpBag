using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;

// The MCP server runs as the normal user and speaks MCP over stdio.
// The tools read only, except SessionTools (start_session, end_session, exec), which run jumpbag.exe and its rules.
JumpBag.Core.ProcessRunner.DisableCurrentDirectorySearch();
var builder = Host.CreateApplicationBuilder(args);

// stdout carries the protocol, so logs go to stderr.
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);

var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation { Name = "jumpbag", Title = "Windows diagnosis and administrator sessions", Version = version };
        options.ServerInstructions = Instructions.Text;
    })
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();
