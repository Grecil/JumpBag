using JumpBag.Core.Devices;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>The drivers pack's read-only steps against this machine's real devices. Nothing is rolled back here.</summary>
public sealed class DriversPackTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-drivers-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static string Packs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "packs");
    }

    private static object? Call(ScriptSession session, string actionId, string function, string device)
    {
        var action = ActionCatalog.Load(Packs()).Find(actionId)!;
        return session.Invoke(Path.Combine(action.ActionsDirectory, "drivers.ps1"), function, new Dictionary<string, object?> { ["device"] = device }, action.Manifest.Commands).LastOrDefault();
    }

    [Theory]
    [InlineData("drivers.backup", "")]
    [InlineData("drivers.rollback", "device=Some Audio Device")]
    [InlineData("drivers.rollback-network", "device=Some Wi-Fi Adapter")]
    [InlineData("drivers.rollback-display", "device=Some GPU")]
    public void EveryActionPlansCleanly(string actionId, string parameters)
    {
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));
        var raw = parameters.Length == 0 ? new Dictionary<string, string>() : new Dictionary<string, string> { [parameters.Split('=')[0]] = parameters.Split('=', 2)[1] };

        var plan = engine.Plan(actionId, raw);

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
    }

    [Fact]
    public void AnUnknownDeviceIsExplained()
    {
        using var session = new ScriptSession();

        var error = Assert.Throws<ScriptFailedException>(() => Call(session, "drivers.rollback", "CanRollBack", "No Such Device 12345"));
        Assert.Contains("No connected device is named", error.Message, StringComparison.Ordinal);

        var state = Assert.IsType<System.Collections.Hashtable>(Call(session, "drivers.rollback", "GetDeviceDriver", "No Such Device 12345"));
        Assert.Equal(false, state["present"]);
    }

    [Fact]
    public void BackupSecurityHelpersResolveInTheRealRunspace()
    {
        var action = ActionCatalog.Load(Packs()).Find("drivers.rollback")!;
        var script = Path.Combine(action.ActionsDirectory, "drivers.ps1");
        using var session = new ScriptSession();

        session.Invoke(script, "Assert-TrustedBackup", new Dictionary<string, object?> { ["Path"] = Path.Combine(scratch, "missing") }, action.Manifest.Commands);
        session.Invoke(script, "Secure-BackupRoot", new Dictionary<string, object?> { ["Root"] = Path.Combine(scratch, "parent", "driver-backups") }, action.Manifest.Commands);
        Assert.NotNull(typeof(JumpBag.Core.Watcher.WatchFolder).GetMethod("Secure", [typeof(string), typeof(System.Security.Principal.SecurityIdentifier)]));
    }

    [Fact]
    public void EveryRealDeviceGetsAClearAnswerInsideTheLockedDownSession()
    {
        string[] expected = ["Windows' own driver", "nothing to roll back to", "basic driver", "use different drivers", "which is newer, not older"];
        string[] general = ["MEDIA", "BLUETOOTH", "CAMERA", "IMAGE", "BIOMETRIC", "PRINTER"];
        var devices = DevicesCollector.Collect().Devices.Where(d => d.Installed is not null).Take(25).ToList();
        if (devices.Count == 0)
            return; // pnputil without XML output (older Windows)

        using var session = new ScriptSession();
        foreach (var device in devices)
        {
            var (actionId, check) = device.Class.ToUpperInvariant() switch
            {
                "NET" => ("drivers.rollback-network", "CanRollBackNetwork"),
                "DISPLAY" => ("drivers.rollback-display", "CanRollBackDisplay"),
                _ => ("drivers.rollback", "CanRollBack"),
            };

            try
            {
                Assert.Equal(true, Call(session, actionId, check, device.Name));
                var state = Assert.IsType<System.Collections.Hashtable>(Call(session, actionId, "GetDeviceDriver", device.Name));
                Assert.Equal(device.Installed!.Version, state["version"]);
            }
            catch (ScriptFailedException ex)
            {
                // "this action handles ..." is only right for classes no rollback action covers. (A bug once
                // made every device fail that way, with an empty class, and this test has to catch it.)
                var otherClass = ex.Message.Contains("this action handles", StringComparison.Ordinal)
                    && !ex.Message.Contains("is a  device", StringComparison.Ordinal)
                    && actionId == "drivers.rollback" && !general.Contains(device.Class.ToUpperInvariant());
                Assert.True(otherClass || expected.Any(e => ex.Message.Contains(e, StringComparison.Ordinal)), $"{device.Name} ({device.Class}): {ex.Message}");
            }
        }
    }
}
