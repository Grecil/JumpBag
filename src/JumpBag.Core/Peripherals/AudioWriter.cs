using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace JumpBag.Core.Peripherals;

/// <summary>
/// Sets the default playback or recording device for the engine's set_audio_default. Windows has no documented
/// API for this; Sound settings use IPolicyConfig, which audio tools such as EarTrumpet also rely on.
/// </summary>
public static class AudioWriter
{
    private const int Render = 0;
    private const int Capture = 1;
    private const int Console = 0;        // eConsole: what most apps use
    private const int Communications = 2; // eCommunications: calls

    private static int Flow(string direction) => direction switch
    {
        "playback" => Render,
        "recording" => Capture,
        _ => throw new InvalidOperationException($"Unknown direction '{direction}'; use playback or recording."),
    };

    /// <summary>The ids of the active devices with this name. Names come from get_audio_devices.</summary>
    private static List<string> Find(string name, string direction) =>
        Endpoints(Flow(direction)).Where(e => e.Active && string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)).Select(e => e.Id).ToList();

    private static string FindOne(string name, string direction) => Find(name, direction) switch
    {
        [var id] => id,
        [] => throw new InvalidOperationException($"No active {direction} device is named '{name}'. Use the name get_audio_devices shows."),
        _ => throw new InvalidOperationException($"Several active {direction} devices are named '{name}'; choose it in Settings, System, Sound."),
    };

    /// <summary>What set_audio_default saves: the default and communications devices, by name and id.</summary>
    public static JsonObject State(string direction)
    {
        var flow = Flow(direction);
        var endpoints = Endpoints(flow);
        string? NameOf(string? id) => endpoints.FirstOrDefault(e => e.Id == id)?.Name;
        var main = DefaultId(flow, Console);
        var calls = DefaultId(flow, Communications);
        return new JsonObject
        {
            ["direction"] = direction,
            ["default"] = main,
            ["defaultName"] = NameOf(main),
            ["communications"] = calls,
            ["communicationsName"] = NameOf(calls),
        };
    }

    /// <summary>Makes a device the default; role is "all" (apps and calls), "apps" or "calls".</summary>
    public static void SetDefault(string name, string direction, string role)
    {
        var id = FindOne(name, direction);
        if (role is "all" or "apps")
        {
            SetEndpoint(id, Console);
            SetEndpoint(id, 1); // eMultimedia, kept with eConsole as Sound settings does
        }

        if (role is "all" or "calls")
            SetEndpoint(id, Communications);
    }

    /// <summary>Puts back what State saved, by device id (names can repeat).</summary>
    public static void Restore(JsonNode saved)
    {
        if (saved["default"]?.GetValue<string>() is { } main)
        {
            SetEndpoint(main, Console);
            SetEndpoint(main, 1);
        }

        if (saved["communications"]?.GetValue<string>() is { } calls)
            SetEndpoint(calls, Communications);
    }

    private static void SetEndpoint(string id, int role)
    {
        var policy = (IPolicyConfig)new PolicyConfigClient();
        try
        {
            Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(id, role));
        }
        finally
        {
            Marshal.ReleaseComObject(policy);
        }
    }

    // ----- endpoints (MMDevice API) -----

    private sealed record Endpoint(string Id, string Name, bool Active);

    private static List<Endpoint> Endpoints(int flow)
    {
        var result = new List<Endpoint>();
        foreach (var device in AudioCollector.Endpoints(flow))
            result.Add(new Endpoint(device.Id, device.Name, device.State == 1));
        return result;
    }

    private static string? DefaultId(int flow, int role) => AudioCollector.DefaultEndpointId(flow, role);

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient;

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string id, IntPtr format);
        [PreserveSig] int GetDeviceFormat(string id, [MarshalAs(UnmanagedType.Bool)] bool defaultFormat, IntPtr format);
        [PreserveSig] int ResetDeviceFormat(string id);
        [PreserveSig] int SetDeviceFormat(string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string id, [MarshalAs(UnmanagedType.Bool)] bool defaultPeriod, IntPtr defaultPeriodOut, IntPtr minimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string id, IntPtr period);
        [PreserveSig] int GetShareMode(string id, IntPtr mode);
        [PreserveSig] int SetShareMode(string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string id, IntPtr key, IntPtr value);
        [PreserveSig] int SetPropertyValue(string id, IntPtr key, IntPtr value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility(string id, [MarshalAs(UnmanagedType.Bool)] bool visible);
    }
}
