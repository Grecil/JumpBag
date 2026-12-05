using System.Management.Automation;
using System.Runtime.InteropServices;
using JumpBag.Core.Developer;
using Microsoft.Win32;

namespace JumpBag.Engine;

/// <summary>
/// Edit-PathVariable: changes the user or machine PATH for pack scripts. PowerShell's registry cmdlets
/// expand %variables% on read, which would bake them into PATH; this reads and writes the raw value, keeps
/// its type, never removes Windows' own folders (only their repeats), and tells running programs it changed.
/// </summary>
[Cmdlet(VerbsData.Edit, "PathVariable")]
[OutputType(typeof(string))]
public sealed class PathVariableCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    [ValidateSet("user", "machine")]
    public string Scope { get; set; } = "";

    [Parameter(Mandatory = true)]
    [ValidateSet("Dedupe", "Remove", "Add", "Restore")]
    public string Operation { get; set; } = "";

    /// <summary>The folder to remove or add.</summary>
    [Parameter]
    public string? Entry { get; set; }

    /// <summary>For Add: start (found first) or end.</summary>
    [Parameter]
    [ValidateSet("start", "end")]
    public string Position { get; set; } = "end";

    /// <summary>For Restore: the whole value a capture saved; null or empty when the value didn't exist.</summary>
    [Parameter]
    public string? Value { get; set; }

    /// <summary>For Restore: whether the value existed when it was captured.</summary>
    [Parameter]
    public SwitchParameter Existed { get; set; }

    /// <summary>Change nothing; return true when the operation is already done (nothing left to dedupe, remove or move).</summary>
    [Parameter]
    public SwitchParameter Test { get; set; }

    internal static string Edit(string scope, string operation, string raw, string? entry, string position)
    {
        var entries = PathVariable.Split(raw);
        switch (operation)
        {
            case "Dedupe":
            {
                var earlier = scope == "user" ? PathVariable.Split(PathVariable.Raw("machine")) : null;
                return string.Join(';', PathVariable.Dedupe(entries, earlier).Kept);
            }

            case "Remove":
            {
                var target = PathVariable.Normalize(Required(entry));
                var count = entries.Count(e => PathVariable.Normalize(e) == target);
                if (count == 0)
                    throw new InvalidOperationException($"The {scope} PATH has no entry '{entry}'.");

                // Windows' own folders stay: only their repeats go, and the first copy is kept.
                var windowsFolder = PathVariable.IsWindowsFolder(entry!);
                if (windowsFolder && count == 1)
                    throw new InvalidOperationException($"{entry} is one of Windows' own folders, and Windows needs it on PATH.");

                var kept = new List<string>();
                var firstKept = false;
                foreach (var e in entries)
                {
                    if (PathVariable.Normalize(e) != target)
                        kept.Add(e);
                    else if (windowsFolder && !firstKept)
                    {
                        kept.Add(e);
                        firstKept = true;
                    }
                }

                return string.Join(';', kept);
            }

            case "Add":
            {
                var folder = Required(entry).Trim().Trim('"');
                if (folder.Contains(';', StringComparison.Ordinal))
                    throw new InvalidOperationException("A PATH entry can't contain ';'.");
                if (!Directory.Exists(Environment.ExpandEnvironmentVariables(folder)))
                    throw new InvalidOperationException($"{folder} doesn't exist.");
                var target = PathVariable.Normalize(folder);
                var rest = entries.Where(e => PathVariable.Normalize(e) != target).ToList();
                if (position == "start")
                    rest.Insert(0, folder);
                else
                    rest.Add(folder);
                return string.Join(';', rest);
            }

            default:
                throw new ArgumentException($"Unknown operation {operation}.");
        }
    }

    private static string Required(string? entry) =>
        string.IsNullOrWhiteSpace(entry) ? throw new ArgumentException("Entry is required.") : entry;

    /// <summary>True when the operation would change nothing.</summary>
    internal static bool Done(string scope, string operation, string raw, string? entry, string position)
    {
        try
        {
            return Edit(scope, operation, raw, entry, position) == raw;
        }
        catch (InvalidOperationException) when (operation == "Remove")
        {
            return true; // no such entry, or only Windows' own single copy: nothing to remove
        }
    }

    protected override void ProcessRecord()
    {
        if (Test)
        {
            WriteObject(Done(Scope, Operation, PathVariable.Raw(Scope), Entry, Position));
            return;
        }

        using var key = PathVariable.Open(Scope, writable: true) ?? throw new InvalidOperationException($"The {Scope} environment key doesn't exist.");
        var kind = Kind(key);

        if (Operation == "Restore")
        {
            if (Existed)
                key.SetValue("Path", Value ?? "", kind);
            else
                key.DeleteValue("Path", throwOnMissingValue: false);
        }
        else
        {
            var raw = PathVariable.Raw(Scope);
            var updated = Edit(Scope, Operation, raw, Entry, Position);
            if (updated.Length > 32767)
                throw new InvalidOperationException("PATH would be longer than Windows allows (32,767 characters).");
            if (updated != raw)
                key.SetValue("Path", updated, kind);
            WriteObject(updated == raw ? "unchanged" : updated);
        }

        Broadcast();
    }

    /// <summary>
    /// For jumpbag setup: puts a folder at the end of the user's PATH, or takes it off, unless it's so already.
    /// Returns whether PATH changed.
    /// </summary>
    public static bool SetUserEntry(string folder, bool present)
    {
        var raw = PathVariable.Raw("user");
        var target = PathVariable.Normalize(folder);
        if (PathVariable.Split(raw).Any(e => PathVariable.Normalize(e) == target) == present)
            return false;

        var updated = Edit("user", present ? "Add" : "Remove", raw, folder, "end");
        if (updated.Length > 32767)
            throw new InvalidOperationException("PATH would be longer than Windows allows (32,767 characters).");
        using var key = PathVariable.Open("user", writable: true) ?? throw new InvalidOperationException("The user environment key doesn't exist.");
        key.SetValue("Path", updated, Kind(key));
        Broadcast();
        return true;
    }

    /// <summary>The stored type of PATH, kept on write: %variables% in it stay variables.</summary>
    private static RegistryValueKind Kind(RegistryKey key)
    {
        var kind = key.GetValueNames().Contains("Path", StringComparer.OrdinalIgnoreCase) ? key.GetValueKind("Path") : RegistryValueKind.ExpandString;
        return kind is RegistryValueKind.String or RegistryValueKind.ExpandString ? kind : RegistryValueKind.ExpandString;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

    /// <summary>WM_SETTINGCHANGE "Environment", so Explorer and new terminals see the new PATH without signing out.</summary>
    private static void Broadcast() =>
        SendMessageTimeout(new IntPtr(0xffff), 0x001A, UIntPtr.Zero, "Environment", 0x0002, 3000, out _);
}
