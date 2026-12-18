using System.Diagnostics;
using System.Management.Automation;
using System.Text.RegularExpressions;

namespace JumpBag.Engine;

/// <summary>
/// Invoke-WslManagement: the only way pack scripts reach wsl.exe. wsl.exe itself is refused in a pack's
/// commands because it can run any Linux command; this cmdlet runs only fixed management operations with
/// checked arguments, passed without a shell.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "WslManagement")]
[OutputType(typeof(string))]
public sealed partial class WslManagementCommand : PSCmdlet
{
    [Parameter(Mandatory = true, Position = 0)]
    [ValidateSet("Shutdown", "Terminate", "SetDefault", "Move", "Unregister", "Update", "Running")]
    public string Operation { get; set; } = "";

    [Parameter]
    public string? Distro { get; set; }

    [Parameter]
    public string? Location { get; set; }

    /// <summary>Don't fail on a non-zero exit (terminating a distro that isn't running, for example).</summary>
    [Parameter]
    public SwitchParameter AllowFailure { get; set; }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex DistroName();

    [GeneratedRegex(@"^[A-Za-z]:\\[^""<>|?*\r\n]+$")]
    private static partial Regex FolderPath();

    internal static List<string> Arguments(string operation, string? distro, string? location)
    {
        string Name() => distro is not null && DistroName().IsMatch(distro)
            ? distro
            : throw new ArgumentException($"'{distro}' isn't a WSL distro name (letters, digits, dot, dash and underscore).");
        string Folder() => location is not null && FolderPath().IsMatch(location)
            ? location
            : throw new ArgumentException($"'{location}' isn't a full folder path such as D:\\WSL\\Ubuntu.");

        return operation switch
        {
            "Shutdown" => ["--shutdown"],
            "Terminate" => ["--terminate", Name()],
            "SetDefault" => ["--set-default", Name()],
            "Move" => ["--manage", Name(), "--move", Folder()],
            "Unregister" => ["--unregister", Name()],
            "Update" => ["--update"],
            "Running" => ["--list", "--running", "--quiet"],
            _ => throw new ArgumentException($"Unknown operation {operation}."),
        };
    }

    internal static string WslPath()
    {
        var store = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WSL", "wsl.exe");
        return File.Exists(store) ? store : Path.Combine(Environment.SystemDirectory, "wsl.exe");
    }

    protected override void ProcessRecord()
    {
        var arguments = Arguments(Operation, Distro, Location).ToList();
        var command = $"wsl {string.Join(' ', arguments)}";
        // Moving a large distro or updating WSL can take minutes. WSL_UTF8 stops wsl.exe writing UTF-16.
        var result = JumpBag.Core.ProcessRunner.Run(WslPath(), arguments, TimeSpan.FromMinutes(30), environment: new Dictionary<string, string> { ["WSL_UTF8"] = "1" })
            ?? throw new InvalidOperationException("wsl.exe didn't start.");
        if (result.TimedOut)
            throw new TimeoutException($"{command} took more than 30 minutes and was stopped.");

        var text = (result.Output + result.Error).Trim();
        if (result.ExitCode != 0 && !AllowFailure)
            throw new InvalidOperationException($"{command} failed: {text}");
        WriteObject(text);
    }
}
