using System.Runtime.InteropServices;
using JumpBag.Core;

namespace JumpBag.Engine.Checkpoints;

internal sealed record PowerSetting(string Scheme, string Sub, string Setting, string Name, uint Ac, uint Dc);

internal sealed class PowerSnapshot
{
    public string? Active { get; set; }
    public Dictionary<string, string> Schemes { get; set; } = [];
    public List<PowerSetting> Settings { get; set; } = [];
}

internal sealed record PowerChange(string Kind, string Scheme, PowerSetting? Setting, string? Value);

/// <summary>
/// Power plans: which is active, and every setting's effective value on AC and on battery, read through Windows'
/// power API. A plan stores only the settings someone overrode, and the defaults come from several places, so the
/// effective values are what's compared. Each plan is also exported, so a deleted one can be imported again.
/// Rollback uses powercfg, which applies to the running system.
/// </summary>
internal sealed class PowerArea : ICheckpointArea
{
    public string Name => "power";

    private const string FileName = "power.json";
    private const string ExportFolder = "power";

    public void Capture(CheckpointInfo info, string folder, List<string> notes)
    {
        var snapshot = Read(notes);
        if (snapshot is null)
            return;
        AreaFile.Write(folder, FileName, snapshot);
        Directory.CreateDirectory(Path.Combine(folder, ExportFolder));
        foreach (var scheme in snapshot.Schemes.Keys)
            Powercfg(["/export", Path.Combine(folder, ExportFolder, scheme + ".pow"), scheme]);
    }

    public List<Change> Diff(CheckpointInfo info, string folder, List<string> notes)
    {
        if (AreaFile.Read<PowerSnapshot>(folder, FileName) is not { } old || Read(notes) is not { } now)
            return [];
        return Compare(old, now, folder);
    }

    internal static List<Change> Compare(PowerSnapshot old, PowerSnapshot now, string? folder = null)
    {
        var changes = new List<Change>();
        string Plan(string guid) => old.Schemes.GetValueOrDefault(guid) ?? now.Schemes.GetValueOrDefault(guid) ?? guid;

        foreach (var (guid, name) in old.Schemes.Where(s => !now.Schemes.ContainsKey(s.Key)))
        {
            var export = folder is null ? null : Path.Combine(folder, ExportFolder, guid + ".pow");
            changes.Add(Make("removed", $"power plan {name} ({guid})", name, null, new PowerChange("removed-scheme", guid, null, null),
                export is not null && File.Exists(export) ? null : "the plan wasn't exported"));
        }

        foreach (var (guid, name) in now.Schemes.Where(s => !old.Schemes.ContainsKey(s.Key)))
            changes.Add(Make("added", $"power plan {name} ({guid})", null, name, new PowerChange("added-scheme", guid, null, null)));

        if (old.Active is not null && !string.Equals(old.Active, now.Active, StringComparison.OrdinalIgnoreCase))
            changes.Add(Make("changed", "active power plan", Plan(old.Active), now.Active is null ? null : Plan(now.Active), new PowerChange("active", old.Active, null, null)));

        var current = now.Settings.ToDictionary(s => (s.Scheme, s.Sub, s.Setting));
        foreach (var setting in old.Settings.Where(s => now.Schemes.ContainsKey(s.Scheme)))
        {
            if (!current.TryGetValue((setting.Scheme, setting.Sub, setting.Setting), out var value))
                continue;
            if (value.Ac != setting.Ac)
                changes.Add(Make("changed", $"{Plan(setting.Scheme)}: {setting.Name} (plugged in)", setting.Ac.ToString(), value.Ac.ToString(), new PowerChange("ac", setting.Scheme, setting, setting.Ac.ToString())));
            if (value.Dc != setting.Dc)
                changes.Add(Make("changed", $"{Plan(setting.Scheme)}: {setting.Name} (on battery)", setting.Dc.ToString(), value.Dc.ToString(), new PowerChange("dc", setting.Scheme, setting, setting.Dc.ToString())));
        }

        return changes;
    }

    private static Change Make(string what, string item, string? before, string? after, PowerChange key, string? cantPutBack = null) => new()
    {
        Area = "power",
        Item = item,
        What = what,
        Before = before,
        After = after,
        CantPutBack = cantPutBack,
        Key = key,
    };

    public void Restore(CheckpointInfo info, string folder, IReadOnlyList<Change> changes, RestoreLog log)
    {
        var old = AreaFile.Read<PowerSnapshot>(folder, FileName);
        void Run(Change change, string[] arguments, string did)
        {
            var result = Powercfg(arguments);
            log.Record(change, result is { Succeeded: true }, result is { Succeeded: true } ? did : $"powercfg {string.Join(' ', arguments)} failed: {AreaFile.Failure(result)}");
        }

        // Plans first (a deleted one comes back before its settings or the active plan refer to it), then settings,
        // then the active plan, which also applies the settings to the running system.
        foreach (var change in changes.Where(c => ((PowerChange)c.Key!).Kind == "removed-scheme"))
        {
            var scheme = ((PowerChange)change.Key!).Scheme;
            Run(change, ["/import", Path.Combine(folder, ExportFolder, scheme + ".pow"), scheme], "plan imported");
        }

        foreach (var change in changes.Where(c => ((PowerChange)c.Key!).Kind is "ac" or "dc"))
        {
            var power = (PowerChange)change.Key!;
            Run(change, [power.Kind == "ac" ? "/setacvalueindex" : "/setdcvalueindex", power.Scheme, power.Setting!.Sub, power.Setting.Setting, power.Value!], "set");
        }

        var active = changes.FirstOrDefault(c => ((PowerChange)c.Key!).Kind == "active");
        if (active is not null)
            Run(active, ["/setactive", ((PowerChange)active.Key!).Scheme], "made active");
        else if (changes.Count > 0)
            Powercfg(["/setactive", "scheme_current"]);

        foreach (var change in changes.Where(c => ((PowerChange)c.Key!).Kind == "added-scheme"))
        {
            var scheme = ((PowerChange)change.Key!).Scheme;
            if (old?.Active is { } previous && ActiveScheme() is { } now && now.Equals(scheme, StringComparison.OrdinalIgnoreCase))
                Powercfg(["/setactive", previous]);
            Run(change, ["/delete", scheme], "plan deleted");
        }
    }

    private static ProcessResult? Powercfg(string[] arguments) =>
        ProcessRunner.Run(RegistryArea.System32("powercfg.exe"), arguments, TimeSpan.FromSeconds(60));

    // ---- reading through powrprof ----------------------------------------------------------------------------

    private const uint AccessScheme = 16, AccessSubgroup = 17, AccessIndividualSetting = 18;

    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(IntPtr root, IntPtr scheme, IntPtr subgroup, uint access, uint index, byte[] buffer, ref uint size);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr active);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    private static extern uint PowerReadFriendlyName(IntPtr root, IntPtr scheme, IntPtr subgroup, IntPtr setting, byte[]? buffer, ref uint size);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    internal static string? ActiveScheme()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var pointer) != 0)
            return null;
        try
        {
            return Marshal.PtrToStructure<Guid>(pointer).ToString();
        }
        finally
        {
            LocalFree(pointer);
        }
    }

    internal static PowerSnapshot? Read(List<string> notes)
    {
        try
        {
            var snapshot = new PowerSnapshot { Active = ActiveScheme() };
            foreach (var scheme in Enumerate(AccessScheme, null, null))
            {
                snapshot.Schemes[scheme.ToString()] = FriendlyName(scheme, null, null) ?? scheme.ToString();
                foreach (var sub in Enumerate(AccessSubgroup, scheme, null))
                {
                    foreach (var setting in Enumerate(AccessIndividualSetting, scheme, sub))
                    {
                        var (s, g, t) = (scheme, sub, setting);
                        if (PowerReadACValueIndex(IntPtr.Zero, ref s, ref g, ref t, out var ac) != 0 || PowerReadDCValueIndex(IntPtr.Zero, ref s, ref g, ref t, out var dc) != 0)
                            continue;
                        snapshot.Settings.Add(new PowerSetting(scheme.ToString(), sub.ToString(), setting.ToString(), FriendlyName(null, sub, setting) ?? setting.ToString(), ac, dc));
                    }
                }
            }

            return snapshot;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            notes.Add($"power: power plans couldn't be read ({ex.Message}).");
            return null;
        }
    }

    private static List<Guid> Enumerate(uint access, Guid? scheme, Guid? subgroup)
    {
        var found = new List<Guid>();
        using var schemePin = Pin(scheme);
        using var subPin = Pin(subgroup);
        for (uint index = 0; ; index++)
        {
            var buffer = new byte[16];
            uint size = 16;
            if (PowerEnumerate(IntPtr.Zero, schemePin.Address, subPin.Address, access, index, buffer, ref size) != 0)
                return found;
            found.Add(new Guid(buffer));
        }
    }

    private static string? FriendlyName(Guid? scheme, Guid? subgroup, Guid? setting)
    {
        using var schemePin = Pin(scheme);
        using var subPin = Pin(subgroup);
        using var settingPin = Pin(setting);
        uint size = 0;
        if (PowerReadFriendlyName(IntPtr.Zero, schemePin.Address, subPin.Address, settingPin.Address, null, ref size) != 0 || size == 0)
            return null;
        var buffer = new byte[size];
        if (PowerReadFriendlyName(IntPtr.Zero, schemePin.Address, subPin.Address, settingPin.Address, buffer, ref size) != 0)
            return null;
        var name = System.Text.Encoding.Unicode.GetString(buffer).TrimEnd('\0');
        return name.Length > 0 ? name : null;
    }

    /// <summary>A GUID in unmanaged memory for the duration of a call, or a null pointer.</summary>
    private sealed class Pinned(Guid? value) : IDisposable
    {
        public IntPtr Address { get; } = value is { } guid ? Allocate(guid) : IntPtr.Zero;

        private static IntPtr Allocate(Guid guid)
        {
            var memory = Marshal.AllocHGlobal(16);
            Marshal.StructureToPtr(guid, memory, false);
            return memory;
        }

        public void Dispose()
        {
            if (Address != IntPtr.Zero)
                Marshal.FreeHGlobal(Address);
        }
    }

    private static Pinned Pin(Guid? value) => new(value);
}
