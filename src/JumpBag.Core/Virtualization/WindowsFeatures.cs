using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using JumpBag.Core.Insight;

namespace JumpBag.Core.Virtualization;

/// <summary>
/// An optional Windows feature's state through the DISM API, which (unlike Win32_OptionalFeature) shows
/// changes waiting for a restart. Needs administrator rights.
/// </summary>
public static class WindowsFeatures
{
    [DllImport("dismapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DismInitialize(int logLevel, string? logFilePath, string? scratchDirectory);

    [DllImport("dismapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DismOpenSession(string imagePath, string? windowsDirectory, string? systemDrive, out uint session);

    [DllImport("dismapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DismGetFeatureInfo(uint session, string featureName, string? identifier, int packageIdentifier, out IntPtr featureInfo);

    [DllImport("dismapi.dll")]
    private static extern int DismDelete(IntPtr dismStructure);

    [DllImport("dismapi.dll")]
    private static extern int DismCloseSession(uint session);

    [DllImport("dismapi.dll")]
    private static extern int DismShutdown();

    /// <summary>
    /// DismPackageFeatureState: 0 not present, 1 uninstall pending, 2 staged (off), 3 removed (off, files
    /// removed), 4 installed (on), 5 install pending, 6 superseded, 7 partially installed.
    /// </summary>
    public static string StateName(int state) => state switch
    {
        0 => "not present",
        1 => "off after restart",
        2 => "off",
        3 => "off (files removed)",
        4 => "on",
        5 => "on after restart",
        6 => "superseded",
        7 => "partly on",
        _ => $"state {state}",
    };

    /// <summary>Whether the feature is (or will be after a restart) on.</summary>
    public static bool IsOn(int state) => state is 4 or 5 or 7;

    /// <summary>{name, enabled, state} for capture and checks.</summary>
    public static JsonObject State(string name)
    {
        var state = RawState(name);
        return new JsonObject { ["name"] = name, ["enabled"] = IsOn(state), ["state"] = StateName(state) };
    }

    public static int RawState(string name)
    {
        lock (RepairCollector.DismLock)
        {
            Check(DismInitialize(0, null, null), "start DISM");
            try
            {
                Check(DismOpenSession(RepairCollector.OnlineImage, null, null, out var session), "open the running Windows image");
                try
                {
                    var hr = DismGetFeatureInfo(session, name, null, 0, out var info);
                    if (hr < 0)
                        throw new InvalidOperationException($"Windows has no optional feature named '{name}' (DISM error 0x{hr:X8}).");
                    try
                    {
                        // DismFeatureInfo is packed: FeatureName (a pointer), then FeatureState.
                        return Marshal.ReadInt32(info, IntPtr.Size);
                    }
                    finally
                    {
                        DismDelete(info);
                    }
                }
                finally
                {
                    DismCloseSession(session);
                }
            }
            finally
            {
                DismShutdown();
            }
        }
    }

    [DllImport("dismapi.dll", CharSet = CharSet.Unicode)]
    private static extern int DismGetFeatures(uint session, string? identifier, int packageIdentifier, out IntPtr features, out uint count);

    /// <summary>Every optional feature and its raw state (see <see cref="StateName"/>). Needs administrator rights.</summary>
    public static Dictionary<string, int> All()
    {
        lock (RepairCollector.DismLock)
        {
            Check(DismInitialize(0, null, null), "start DISM");
            try
            {
                Check(DismOpenSession(RepairCollector.OnlineImage, null, null, out var session), "open the running Windows image");
                try
                {
                    Check(DismGetFeatures(session, null, 0, out var features, out var count), "list Windows features");
                    try
                    {
                        // DismFeature is packed: FeatureName (a pointer), then State.
                        var size = IntPtr.Size + 4;
                        var all = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        for (var i = 0; i < count; i++)
                        {
                            var item = features + (i * size);
                            if (Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) is { } name)
                                all[name] = Marshal.ReadInt32(item, IntPtr.Size);
                        }

                        return all;
                    }
                    finally
                    {
                        DismDelete(features);
                    }
                }
                finally
                {
                    DismCloseSession(session);
                }
            }
            finally
            {
                DismShutdown();
            }
        }
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0)
        {
            throw new InvalidOperationException(hr == unchecked((int)0x800702E4) || hr == unchecked((int)0x80070005)
                ? $"Couldn't {what}: reading Windows features needs administrator rights."
                : $"Couldn't {what} (DISM error 0x{hr:X8}).");
        }
    }
}
