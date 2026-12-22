using System.Globalization;
using System.Management;
using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace JumpBag.Engine;

/// <summary>A check's outcome. Definite means retrying can't change it (a person answered No), so the engine doesn't retry.</summary>
public sealed record CheckResult(bool Ok, string Detail, bool Definite = false);

/// <summary>
/// Built-in preconditions, capture providers and checks, plus "script" steps that call pack functions.
/// Everything built in here only reads; changes happen only in a pack's apply and rollback scripts.
/// </summary>
internal sealed class StepRunner(CatalogAction action, IReadOnlyDictionary<string, object> parameters) : IDisposable
{
    private ScriptSession? session;

    public void Dispose() => session?.Dispose();

    public static IReadOnlySet<string> Preconditions { get; } = Set("os_build_at_least", "registry_key_exists", "registry_write_allowed", "service_change_allowed", "path_change_allowed", "delete_allowed", "service_exists", "adapter_exists", "wsl_distro_exists", "hibernation_supported", "script");

    public static IReadOnlySet<string> Captures { get; } = Set("registry_value", "service_state", "dns_servers", "display_mode", "audio_defaults", "windows_feature", "wsl_config", "wsl_distro", "script");

    public static IReadOnlySet<string> Checks { get; } = Set(
        "registry_value_equals", "registry_value_absent", "file_exists", "file_absent", "service_state_is",
        "internet_reachable", "resolve", "gateway_reachable", "recycle_bin_empty", "dns_servers_equal", "dns_answers", "component_store_healthy", "display_active", "display_confirmed", "display_mode_is", "audio_default_is", "windows_feature_is", "wsl_config_is", "script");

    // ----- capture -----

    public JsonNode Capture(string provider, JsonNode? args) => provider switch
    {
        "registry_value" => RegistryValueState(Arg(args, "path"), Arg(args, "name")),
        "service_state" => ServiceState(Arg(args, "name")),
        "dns_servers" => DnsServersState(Arg(args, "adapter")),
        "display_mode" => JumpBag.Core.Peripherals.DisplayWriter.State(Arg(args, "display")),
        "audio_defaults" => JumpBag.Core.Peripherals.AudioWriter.State(Arg(args, "direction")),
        "windows_feature" => JumpBag.Core.Virtualization.WindowsFeatures.State(Arg(args, "name")),
        "wsl_config" => JumpBag.Core.Virtualization.WslConfigWriter.State(),
        "wsl_distro" => WslDistroState(Arg(args, "name")),
        "script" => ScriptHost.ToJson(Single(RunScript(ScalarArg(args), new Dictionary<string, object?>()))) ?? new JsonObject(),
        _ => throw new EngineException($"Capture provider '{provider}' is not implemented yet."),
    };

    /// <summary>True when the system is back in the captured state (used to verify rollbacks).</summary>
    public bool Matches(string provider, JsonNode? args, JsonNode captured) =>
        MatchesState(provider, captured, Capture(provider, args));

    /// <summary>True when <paramref name="current"/> matches <paramref name="captured"/> without mutating <paramref name="current"/>.</summary>
    internal static bool MatchesState(string provider, JsonNode captured, JsonNode current)
    {
        if (provider == "service_state")
        {
            // A service may be running or stopped for other reasons; its configuration is what rollback restores.
            return Same(current["exists"], captured["exists"])
                && Same(current["startMode"], captured["startMode"])
                && Same(current["delayedAutoStart"], captured["delayedAutoStart"]);
        }

        // A feature turned back on or off reports "after restart" until the PC restarts; on or off is what counts.
        if (provider == "windows_feature")
            return Same(current["enabled"], captured["enabled"]);

        // A value that didn't exist is restored when it's gone again. Its key may stay, because a later
        // change put other values in it; removing that key would remove them too.
        if (provider == "registry_value" && captured["valueExists"]?.GetValue<bool>() == false)
            return current["valueExists"]?.GetValue<bool>() != true;

        // Entries saved before existingParent was recorded still match on the value itself.
        if (provider == "registry_value" && captured["existingParent"] is null && current is JsonObject now)
        {
            var copy = now.DeepClone().AsObject();
            copy.Remove("existingParent");
            current = copy;
        }

        if (provider == "script" && captured["compare"]?.ToString() == "by-path")
            return SameByPath(current, captured);

        return SameState(current, captured);
    }

    /// <summary>
    /// For script captures of many files (compare: by-path, with items of {path, ...}): restored means every
    /// item that still exists matches what was saved. Files deleted since, and files created since, aren't
    /// part of what the change touched, so they don't count against it.
    /// </summary>
    internal static bool SameByPath(JsonNode? current, JsonNode captured)
    {
        static Dictionary<string, JsonNode?> Items(JsonNode? state) =>
            (state?["items"] as JsonArray ?? [])
                .Where(i => i?["path"] is not null)
                .GroupBy(i => i!["path"]!.ToString(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var now = Items(current);
        var saved = Items(captured);
        return saved.Where(s => now.ContainsKey(s.Key)).All(s => SameState(now[s.Key], s.Value));
    }

    /// <summary>
    /// Deep equality where a number and the same number written as text are equal: state that passes
    /// through a script can come back either way (and older journal entries saved some numbers as text).
    /// </summary>
    internal static bool SameState(JsonNode? a, JsonNode? b) => (a, b) switch
    {
        (null, null) => true,
        (JsonObject x, JsonObject y) => x.Count == y.Count && x.All(pair => y.TryGetPropertyValue(pair.Key, out var other) && SameState(pair.Value, other)),
        (JsonArray x, JsonArray y) => x.Count == y.Count && x.Zip(y).All(pair => SameState(pair.First, pair.Second)),
        (JsonValue x, JsonValue y) => ScalarText(x) == ScalarText(y),
        _ => false,
    };

    private static string ScalarText(JsonValue value) =>
        value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();

    // ----- checks and preconditions -----

    public CheckResult Check(string name, JsonNode? args)
    {
        try
        {
            return name switch
            {
                "os_build_at_least" => OsBuildAtLeast(args),
                "registry_key_exists" => RegistryKeyExists(Arg(args, "path")),
                "registry_write_allowed" => RegistryWriteAllowed(Arg(args, "path"), OptionalArg(args, "name"), OptionalArg(args, "hive"), OptionalArg(args, "value")),
                "recycle_bin_empty" => RecycleBinEmpty(),
                "hibernation_supported" => JumpBag.Core.Insight.PowerCollector.HibernationSupported() is { } supported && !supported
                    ? new CheckResult(false, "this PC can't hibernate: its firmware, or the virtual machine, doesn't offer it")
                    : new CheckResult(true, "hibernation is available"),
                // A core service turned down is a hazard: the plan named it and the person approved it.
                "service_change_allowed" => JumpBag.Core.Safety.Hazards.Service(Arg(args, "name"), OptionalArg(args, "start_type"), CurrentStartType(Arg(args, "name"))) is { } hazard
                    ? new CheckResult(true, $"approved hazard: {hazard.What}")
                    : new CheckResult(true, $"service {Arg(args, "name")} may be reconfigured"),
                // A system location or another account's profile is a hazard: named in the plan, approved by the person.
                "path_change_allowed" => JumpBag.Core.Safety.Hazards.Path(Arg(args, "path")) is { } pathHazard
                    ? new CheckResult(true, $"approved hazard: {pathHazard.What}")
                    : new CheckResult(true, $"{Arg(args, "path")} may be changed"),
                // Your files, an app's data, Windows' own or another account's: a hazard the plan named and the person approved.
                "delete_allowed" => JumpBag.Core.Safety.Hazards.Delete(Arg(args, "path")) is { } deleteHazard
                    ? new CheckResult(true, $"approved hazard: {deleteHazard.What}")
                    : new CheckResult(true, $"{Arg(args, "path")} is a cache or rebuildable"),
                "service_exists" => ServiceExists(Arg(args, "name")),
                "adapter_exists" => AdapterExists(Arg(args, "name")),
                "registry_value_equals" => RegistryValueEquals(Arg(args, "path"), Arg(args, "name"), Arg(args, "value")),
                "registry_value_absent" => RegistryValueAbsent(Arg(args, "path"), Arg(args, "name")),
                "file_exists" => FileCheck(Arg(args, "path"), shouldExist: true),
                "file_absent" => FileCheck(Arg(args, "path"), shouldExist: false),
                "service_state_is" => ServiceStateIs(args),
                "internet_reachable" => InternetReachable(),
                "resolve" => Resolve(Arg(args, "name"), OptionalInt(args, "timeout_s") ?? 5),
                "gateway_reachable" => GatewayReachable(),
                "dns_servers_equal" => DnsServersEqual(Arg(args, "adapter"), args is JsonObject o ? o["servers"] : null),
                "dns_answers" => DnsAnswers(),
                "component_store_healthy" => ComponentStoreHealthy(),
                "display_active" => DisplayActive(),
                "display_confirmed" => DisplayConfirmed(OptionalInt(args, "seconds") ?? 15),
                "display_mode_is" => DisplayModeIs(Arg(args, "display"), OptionalInt(args, "refresh_hz"), OptionalArg(args, "hdr")),
                "audio_default_is" => AudioDefaultIs(Arg(args, "device"), Arg(args, "direction"), OptionalArg(args, "role") ?? "all"),
                "windows_feature_is" => WindowsFeatureIs(Arg(args, "name"), Arg(args, "state")),
                "wsl_config_is" => WslConfigIs(Arg(args, "key"), OptionalArg(args, "value")),
                "wsl_distro_exists" => WslDistroExists(Arg(args, "name")),
                "script" => ScriptCheck(ScalarArg(args)),
                _ => new CheckResult(false, $"'{name}' is not implemented yet."),
            };
        }
        catch (Exception ex)
        {
            // A check that throws fails with its message, which is usually the clearest explanation.
            return new CheckResult(false, EngineException.Describe(ex));
        }
    }

    // ----- scripts -----

    /// <summary>Calls a pack function with the action's parameters plus <paramref name="extra"/> (such as -Captured).</summary>
    public IReadOnlyList<object?> RunScript(string reference, IDictionary<string, object?> extra)
    {
        var (file, function) = SplitReference(reference);
        var all = parameters.ToDictionary(p => p.Key, p => (object?)p.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in extra)
            all[name] = value;

        session ??= new ScriptSession();
        return session.Invoke(Path.Combine(action.ActionsDirectory, file), function, all, action.Manifest.Commands);
    }

    internal static (string File, string Function) SplitReference(string reference)
    {
        var hash = reference.IndexOf('#');
        return hash > 0 ? (reference[..hash], reference[(hash + 1)..]) : throw new EngineException($"Bad script reference '{reference}'.");
    }

    private CheckResult ScriptCheck(string reference)
    {
        var output = RunScript(reference, new Dictionary<string, object?>());
        var ok = output.Count > 0 && output[^1] is true;
        return new CheckResult(ok, ok ? $"{reference} returned true" : $"{reference} did not return true");
    }

    // ----- implementations -----

    private static CheckResult OsBuildAtLeast(JsonNode? args)
    {
        var wanted = int.Parse(ScalarArg(args), CultureInfo.InvariantCulture);
        var build = Environment.OSVersion.Version.Build;
        return new CheckResult(build >= wanted, $"Windows build {build}, needs {wanted} or later");
    }

    internal static JsonObject RegistryValueState(string path, string name)
    {
        // A key's "(Default)" value: PowerShell names it "(default)", .NET uses an empty name.
        if (name.Equals("(default)", StringComparison.OrdinalIgnoreCase))
            name = "";

        var (hive, subkey) = ParseRegistryPath(path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(subkey, writable: false);
        if (key is null)
            return new JsonObject { ["keyExists"] = false, ["valueExists"] = false, ["existingParent"] = DeepestExisting(root, subkey) };

        // .NET calls the other Win32 types Unknown, and reads no data at all for some (REG_LINK, the resource lists).
        // Those keep their own type and bytes, so restore can write them back exactly.
        var value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (value is null || key.GetValueKind(name) == RegistryValueKind.Unknown)
        {
            if (RegistryWriter.QueryRaw(key, name) is not (var rawType, var raw))
                return new JsonObject { ["keyExists"] = true, ["valueExists"] = false };
            return new JsonObject
            {
                ["keyExists"] = true,
                ["valueExists"] = true,
                ["kind"] = nameof(RegistryValueKind.Unknown),
                ["rawType"] = rawType,
                ["value"] = new JsonArray(raw.Select(b => (JsonNode)JsonValue.Create((int)b)).ToArray()),
            };
        }

        return new JsonObject
        {
            ["keyExists"] = true,
            ["valueExists"] = true,
            ["kind"] = key.GetValueKind(name).ToString(),
            ["value"] = value switch
            {
                byte[] bytes => new JsonArray(bytes.Select(b => (JsonNode)JsonValue.Create((int)b)).ToArray()),
                string[] lines => new JsonArray(lines.Select(l => (JsonNode)JsonValue.Create(l)).ToArray()),
                int number => JsonValue.Create(number),
                long number => JsonValue.Create(number),
                _ => JsonValue.Create(value.ToString()),
            },
        };
    }

    /// <summary>The deepest ancestor of a missing key that exists, so undo can remove the keys a write created below it.</summary>
    internal static string DeepestExisting(RegistryKey root, string subkey)
    {
        var parent = subkey;
        while (parent.LastIndexOf('\\') is var cut and > 0)
        {
            parent = parent[..cut];
            using var key = root.OpenSubKey(parent);
            if (key is not null)
                return parent;
        }

        return "";
    }

    private static CheckResult RegistryKeyExists(string path)
    {
        var (hive, subkey) = ParseRegistryPath(path);
        using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
        using var key = root.OpenSubKey(subkey, writable: false);
        return new CheckResult(key is not null, key is null ? $"{path} does not exist" : $"{path} exists");
    }

    /// <summary>
    /// Refuses paths outside HKCU and HKLM, and (with hive) keys outside the hive an action is meant for. A hazard
    /// is noted, not refused: the plan named it and the person approved it.
    /// </summary>
    private static CheckResult RegistryWriteAllowed(string path, string? name, string? hive, string? value)
    {
        if (JumpBag.Core.Safety.RegistryPaths.Normalize(path) is not { } normalized)
            return new CheckResult(false, $"'{path}' is not a supported registry path. Use HKCU:\\... or HKLM:\\...");
        if (hive is not null && !normalized.StartsWith(hive + "\\", StringComparison.OrdinalIgnoreCase))
            return new CheckResult(false, $"This action only writes under {hive}:\\, not {path}.");

        return JumpBag.Core.Safety.Hazards.Registry(path, name, value) is { } hazard
            ? new CheckResult(true, $"approved hazard: {hazard.What}")
            : new CheckResult(true, $"{normalized} may be written");
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct ShQueryRbInfo
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    private static extern int ShQueryRecycleBin(string? rootPath, ref ShQueryRbInfo info);

    private static CheckResult RecycleBinEmpty()
    {
        var info = new ShQueryRbInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<ShQueryRbInfo>() };
        if (ShQueryRecycleBin(null, ref info) != 0)
            return new CheckResult(false, "the Recycle Bin could not be read");
        return new CheckResult(info.Items == 0, $"{info.Items} item(s) in the Recycle Bin");
    }

    private static CheckResult RegistryValueEquals(string path, string name, string expected)
    {
        var state = RegistryValueState(path, name);
        if (state["valueExists"]?.GetValue<bool>() != true)
            return new CheckResult(false, $"{path}\\{name} is not set");

        var actual = state["value"] switch
        {
            JsonArray array => string.Join(",", array.Select(item => item?.ToString())),
            { } node => node.ToString(),
            null => "",
        };
        var ok = string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
        return new CheckResult(ok, $"{path}\\{name} is '{actual}', expected '{expected}'");
    }

    private static CheckResult RegistryValueAbsent(string path, string name)
    {
        var exists = RegistryValueState(path, name)["valueExists"]?.GetValue<bool>() == true;
        return new CheckResult(!exists, exists ? $"{path}\\{name} is still set" : $"{path}\\{name} is not set");
    }

    private static CheckResult FileCheck(string path, bool shouldExist)
    {
        var full = Environment.ExpandEnvironmentVariables(path);
        var exists = File.Exists(full) || Directory.Exists(full);
        return new CheckResult(exists == shouldExist, exists ? $"{path} exists" : $"{path} does not exist");
    }

    internal static JsonObject ServiceState(string name)
    {
        var escaped = name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
        using var searcher = new ManagementObjectSearcher($"SELECT StartMode, State, DelayedAutoStart FROM Win32_Service WHERE Name = '{escaped}'");
        var service = searcher.Get().Cast<ManagementBaseObject>().FirstOrDefault();
        if (service is null)
            return new JsonObject { ["exists"] = false };

        return new JsonObject
        {
            ["exists"] = true,
            ["startMode"] = service["StartMode"]?.ToString(),
            ["delayedAutoStart"] = service["DelayedAutoStart"] is bool delayed && delayed,
            ["state"] = service["State"]?.ToString(),
        };
    }

    private static CheckResult ServiceExists(string name)
    {
        var exists = ServiceState(name)["exists"]?.GetValue<bool>() == true;
        return new CheckResult(exists, exists ? $"service {name} exists" : $"service {name} does not exist");
    }

    private static CheckResult ServiceStateIs(JsonNode? args)
    {
        var name = Arg(args, "name");
        var state = ServiceState(name);
        if (state["exists"]?.GetValue<bool>() != true)
            return new CheckResult(false, $"service {name} does not exist");

        var problems = new List<string>();
        if (OptionalArg(args, "start_mode") is { } mode)
        {
            var actual = StartType(state["startMode"]?.ToString(), state["delayedAutoStart"]?.GetValue<bool>() == true);
            var wanted = mode.Equals("Auto", StringComparison.OrdinalIgnoreCase) ? "Automatic" : mode;
            if (!string.Equals(actual, wanted, StringComparison.OrdinalIgnoreCase))
                problems.Add($"start type is {actual}, expected {wanted}");
        }
        if (OptionalArg(args, "state") is { } expected && !string.Equals(state["state"]?.ToString(), expected, StringComparison.OrdinalIgnoreCase))
            problems.Add($"state is {state["state"]}, expected {expected}");

        return problems.Count == 0 ? new CheckResult(true, $"service {name} is as expected") : new CheckResult(false, $"service {name}: {string.Join("; ", problems)}");
    }

    /// <summary>A core service's start type now, or null when it doesn't exist (only those need it).</summary>
    internal static string? CurrentStartType(string name)
    {
        if (!JumpBag.Core.Safety.Hazards.IsCoreService(name))
            return null;
        var state = ServiceState(name);
        return state["exists"]?.GetValue<bool>() == true
            ? StartType(state["startMode"]?.ToString(), state["delayedAutoStart"]?.GetValue<bool>() == true)
            : null;
    }

    /// <summary>WMI's StartMode plus the delayed flag, as the start types Set-Service and people use.</summary>
    internal static string StartType(string? startMode, bool delayed) => startMode switch
    {
        "Auto" => delayed ? "AutomaticDelayed" : "Automatic",
        null => "unknown",
        _ => startMode,
    };

    private static CheckResult AdapterExists(string name)
    {
        var exists = NetworkInterface.GetAllNetworkInterfaces().Any(nic => string.Equals(nic.Name, name, StringComparison.OrdinalIgnoreCase));
        return new CheckResult(exists, exists ? $"adapter {name} exists" : $"adapter {name} not found");
    }

    private static CheckResult InternetReachable()
    {
        // The same probe Windows itself uses to decide whether a network has internet access.
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var body = System.Text.Encoding.Latin1.GetString(client.GetByteArrayAsync(new Uri("http://www.msftconnecttest.com/connecttest.txt")).GetAwaiter().GetResult());
            var ok = body.StartsWith("Microsoft Connect Test", StringComparison.Ordinal);
            return new CheckResult(ok, ok ? "internet reachable" : "unexpected response from the connectivity probe");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new CheckResult(false, $"internet not reachable ({ex.GetType().Name})");
        }
    }

    private static CheckResult Resolve(string name, int timeoutSeconds)
    {
        try
        {
            var lookup = Dns.GetHostAddressesAsync(name);
            if (!lookup.Wait(TimeSpan.FromSeconds(timeoutSeconds)))
                return new CheckResult(false, $"resolving {name} timed out");
            return new CheckResult(lookup.Result.Length > 0, $"{name} resolved to {lookup.Result.Length} address(es)");
        }
        catch (AggregateException ex)
        {
            return new CheckResult(false, $"{name} did not resolve ({ex.InnerException?.Message})");
        }
    }

    private static CheckResult GatewayReachable()
    {
        var gateway = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
            .SelectMany(nic => nic.GetIPProperties().GatewayAddresses)
            .Select(g => g.Address)
            .FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
        if (gateway is null)
            return new CheckResult(false, "no default gateway");

        using var ping = new Ping();
        var reply = ping.Send(gateway, 2000);
        if (reply.Status == IPStatus.Success)
            return new CheckResult(true, $"gateway {gateway} answers pings");

        // Many routers, and Windows hosts sharing their connection, drop pings but still answer ARP.
        return JumpBag.Core.Network.LocalLink.AnswersArp(gateway)
            ? new CheckResult(true, $"gateway {gateway} answers on the local network (ARP), though not to pings")
            : new CheckResult(false, $"gateway {gateway}: no answer to pings ({reply.Status}) or ARP");
    }

    /// <summary>The DNS servers fixed on an adapter (IPv4 then IPv6). An empty list means automatic (from the router).</summary>
    internal static JsonObject DnsServersState(string adapter)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => string.Equals(n.Name, adapter, StringComparison.OrdinalIgnoreCase));
        if (nic is null)
            return new JsonObject { ["exists"] = false };

        var (fixedServers, _) = JumpBag.Core.Network.NetworkDiagnoser.RegistryDns(nic.Id);
        return new JsonObject
        {
            ["exists"] = true,
            ["static"] = new JsonArray(fixedServers.Select(Normalize).Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
        };
    }

    /// <summary>
    /// The same servers in the same order, as far as Windows keeps it: it saves IPv4 and IPv6 ones in separate lists,
    /// so only the order within each is kept, and it drops a server given twice.
    /// </summary>
    internal static bool SameDnsServers(IReadOnlyList<string> actual, IReadOnlyList<string> expected)
    {
        static IEnumerable<string> ByFamily(IReadOnlyList<string> servers) =>
            servers.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s.Contains(':')); // OrderBy keeps the order of equals
        return ByFamily(actual).SequenceEqual(ByFamily(expected), StringComparer.OrdinalIgnoreCase);
    }

    private static CheckResult DnsServersEqual(string adapter, JsonNode? servers)
    {
        var state = DnsServersState(adapter);
        if (state["exists"]?.GetValue<bool>() != true)
            return new CheckResult(false, $"adapter {adapter} not found");

        var actual = state["static"]!.AsArray().Select(s => s!.GetValue<string>()).ToList();
        var expected = servers switch
        {
            JsonArray list => list.Select(s => Normalize(s!.ToString())).ToList(),
            JsonValue value when value.ToString().Length > 0 => value.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Normalize).ToList(),
            _ => [],
        };

        static string Describe(List<string> list) => list.Count == 0 ? "automatic" : string.Join(", ", list);
        return new CheckResult(SameDnsServers(actual, expected), $"DNS servers on {adapter}: {Describe(actual)}, expected {Describe(expected)}");
    }

    /// <summary>
    /// At least one DNS server in use answers, asked directly so Windows' cache can't hide a broken server.
    /// Takes no arguments, so a dead-man's switch can use it.
    /// </summary>
    private static CheckResult DnsAnswers()
    {
        var servers = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .Where(nic => nic.GetIPProperties().GatewayAddresses.Count > 0)
            .SelectMany(nic => nic.GetIPProperties().DnsAddresses)
            .Where(address => !address.IsIPv6SiteLocal)
            .Distinct()
            .ToList();
        if (servers.Count == 0)
            return new CheckResult(false, "no DNS servers are set on a connected adapter");

        var answers = JumpBag.Core.Network.DnsProbe.QueryAllAsync(servers).GetAwaiter().GetResult();
        return answers.FirstOrDefault(a => a.Works) is { } working
            ? new CheckResult(true, $"DNS server {working.Server} answered")
            : new CheckResult(false, $"no DNS server answered ({string.Join(", ", answers.Select(a => $"{a.Server}: {a.Result}"))})");
    }

    /// <summary>DISM's quick health check through its API: healthy, repairable or not repairable.</summary>
    private static CheckResult ComponentStoreHealthy()
    {
        var notes = new List<string>();
        var state = JumpBag.Core.Insight.RepairCollector.ComponentStoreHealth(notes);
        return state is null
            ? new CheckResult(false, notes.FirstOrDefault() ?? "the component store's health could not be read (administrator rights are needed)")
            : new CheckResult(state == "healthy", $"the component store is {state}");
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public int StateFlags;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceId;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, int index, ref DisplayDevice info, int flags);

    /// <summary>
    /// A graphics adapter works and drives the desktop: at least one display device is attached to the desktop and
    /// no display adapter reports a problem. Takes no arguments, so a dead-man's switch can use it after a graphics change.
    /// </summary>
    private static CheckResult DisplayActive()
    {
        var attached = 0;
        var info = new DisplayDevice { Size = System.Runtime.InteropServices.Marshal.SizeOf<DisplayDevice>() };
        for (var i = 0; EnumDisplayDevices(null, i, ref info, 0); i++)
        {
            if ((info.StateFlags & 0x1) != 0) // DISPLAY_DEVICE_ATTACHED_TO_DESKTOP
                attached++;
            info.Size = System.Runtime.InteropServices.Marshal.SizeOf<DisplayDevice>();
        }

        using var searcher = new ManagementObjectSearcher("SELECT Name, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE PNPClass = 'Display'");
        var adapters = searcher.Get().Cast<ManagementBaseObject>().ToList();
        var failing = adapters.Where(a => Convert.ToInt32(a["ConfigManagerErrorCode"] ?? 0, CultureInfo.InvariantCulture) != 0).Select(a => a["Name"]?.ToString()).ToList();

        if (attached == 0)
            return new CheckResult(false, "no display is attached to the desktop");
        return failing.Count == 0
            ? new CheckResult(true, $"{attached} display output(s) active, {adapters.Count} graphics adapter(s) working")
            : new CheckResult(false, $"graphics adapter with a problem: {string.Join(", ", failing)}");
    }

    /// <summary>The person at the screen keeps the change (Windows' own "Keep these display settings?" prompt).</summary>
    private static CheckResult DisplayConfirmed(int seconds)
    {
        var (kept, detail) = JumpBag.Core.Peripherals.DisplayWriter.AskToKeep(Math.Clamp(seconds, 5, 120));
        return new CheckResult(kept, detail, Definite: true);
    }

    private static CheckResult DisplayModeIs(string display, int? hz, string? hdr)
    {
        var state = JumpBag.Core.Peripherals.DisplayWriter.State(display);
        if (state["exists"]?.GetValue<bool>() != true)
            return new CheckResult(false, $"display {display} not found");
        var problems = new List<string>();
        if (hz is { } wanted && state["refreshHz"]?.GetValue<int>() != wanted)
            problems.Add($"refresh rate is {state["refreshHz"]} Hz, expected {wanted} Hz");
        if (hdr is { } wantedHdr && !string.Equals(state["hdr"]?.GetValue<string>(), wantedHdr, StringComparison.OrdinalIgnoreCase))
            problems.Add($"HDR is {state["hdr"] ?? "unknown"}, expected {wantedHdr}");
        return problems.Count == 0 ? new CheckResult(true, $"{display} is as expected") : new CheckResult(false, $"{display}: {string.Join("; ", problems)}");
    }

    private static CheckResult WindowsFeatureIs(string name, string state)
    {
        var raw = JumpBag.Core.Virtualization.WindowsFeatures.RawState(name);
        var on = JumpBag.Core.Virtualization.WindowsFeatures.IsOn(raw);
        var wanted = state.Equals("on", StringComparison.OrdinalIgnoreCase);
        return new CheckResult(on == wanted, $"{name} is {JumpBag.Core.Virtualization.WindowsFeatures.StateName(raw)}");
    }

    private static CheckResult WslConfigIs(string key, string? value)
    {
        var ok = JumpBag.Core.Virtualization.WslConfigWriter.Holds(key, string.IsNullOrEmpty(value) ? null : value, out var actual);
        return new CheckResult(ok, $".wslconfig {key} is {actual}");
    }

    private static JumpBag.Core.Virtualization.WslDistro? FindDistro(string name) =>
        JumpBag.Core.Virtualization.WslCollector.Distros(out _, out _).FirstOrDefault(d => d.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static CheckResult WslDistroExists(string name) =>
        FindDistro(name) is { } distro
            ? new CheckResult(true, $"{distro.Name} is registered")
            : new CheckResult(false, $"No WSL distro is named '{name}'. wsl --list shows the names.");

    /// <summary>{exists, name, location, default, diskExists}: what a distro move or removal changes.</summary>
    internal static JsonObject WslDistroState(string name) => FindDistro(name) is { } d
        ? new JsonObject { ["exists"] = true, ["name"] = d.Name, ["location"] = d.Location, ["default"] = d.Default, ["diskExists"] = !d.DiskMissing }
        : new JsonObject { ["exists"] = false };

    private static CheckResult AudioDefaultIs(string device, string direction, string role)
    {
        var state = JumpBag.Core.Peripherals.AudioWriter.State(direction);
        var problems = new List<string>();
        if (role is "all" or "apps" && !string.Equals(state["defaultName"]?.GetValue<string>(), device, StringComparison.OrdinalIgnoreCase))
            problems.Add($"the default is {state["defaultName"]}");
        if (role is "all" or "calls" && !string.Equals(state["communicationsName"]?.GetValue<string>(), device, StringComparison.OrdinalIgnoreCase))
            problems.Add($"the default for calls is {state["communicationsName"]}");
        return problems.Count == 0 ? new CheckResult(true, $"{device} is the {direction} default ({role})") : new CheckResult(false, string.Join("; ", problems));
    }

    private static string Normalize(string address) =>
        IPAddress.TryParse(address, out var parsed) ? parsed.ToString() : address;

    // ----- argument helpers -----

    internal static (RegistryHive Hive, string Subkey) ParseRegistryPath(string path)
    {
        var parts = path.Replace('/', '\\').Split('\\', 2);
        var hive = parts[0].TrimEnd(':').ToUpperInvariant() switch
        {
            "HKCU" or "HKEY_CURRENT_USER" => RegistryHive.CurrentUser,
            "HKLM" or "HKEY_LOCAL_MACHINE" => RegistryHive.LocalMachine,
            "HKCR" or "HKEY_CLASSES_ROOT" => RegistryHive.ClassesRoot,
            "HKU" or "HKEY_USERS" => RegistryHive.Users,
            _ => throw new EngineException($"Unsupported registry path '{path}'. Start it with HKCU:\\ or HKLM:\\."),
        };
        return (hive, parts.Length > 1 ? parts[1] : "");
    }

    private static string Arg(JsonNode? args, string key) =>
        OptionalArg(args, key) ?? throw new EngineException($"Missing argument '{key}'.");

    private static string? OptionalArg(JsonNode? args, string key) =>
        args is JsonObject obj && obj[key] is { } value ? value.ToString() : null;

    private static int? OptionalInt(JsonNode? args, string key) =>
        OptionalArg(args, key) is { } text && int.TryParse(text, CultureInfo.InvariantCulture, out var number) ? number : null;

    private static string ScalarArg(JsonNode? args) =>
        args is JsonValue value ? value.ToString() : throw new EngineException("Expected a single value.");

    private static object? Single(IReadOnlyList<object?> output) => output.Count == 0 ? null : output[^1];

    private static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);

    private static HashSet<string> Set(params string[] names) => new(names, StringComparer.Ordinal);
}
