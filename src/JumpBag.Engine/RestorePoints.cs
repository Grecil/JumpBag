using System.Management;
using JumpBag.Core.Insight;

namespace JumpBag.Engine;

/// <summary>
/// Creates a System Restore point before Confirm-tier changes, as a system-wide safety net on top of
/// each action's own capture and undo. A missing restore point never blocks a change; the journal
/// records whether one was made and why not.
/// </summary>
public static class RestorePoints
{
    private const string Scope = @"root\default";
    private const int ModifySettings = 12;      // RESTOREPOINTTYPE: MODIFY_SETTINGS
    private const int BeginSystemChange = 100;  // EVENTTYPE: BEGIN_SYSTEM_CHANGE

    public static CheckResult TryCreate(string description)
    {
        if (!Elevation.IsElevated())
            return new CheckResult(false, "skipped: creating restore points needs administrator rights");

        try
        {
            var before = NewestSequence();
            using var restore = new ManagementClass(Scope, "SystemRestore", null);
            using var input = restore.GetMethodParameters("CreateRestorePoint");
            input["Description"] = description.Length > 64 ? description[..64] : description;
            input["RestorePointType"] = ModifySettings;
            input["EventType"] = BeginSystemChange;
            using var output = restore.InvokeMethod("CreateRestorePoint", input, null);

            var code = Convert.ToUInt32(output["ReturnValue"], System.Globalization.CultureInfo.InvariantCulture);
            if (code != 0)
                return new CheckResult(false, $"skipped: Windows refused (code {code}); System Protection may be off for the system drive");

            return NewestSequence() > before
                ? new CheckResult(true, "restore point created")
                : new CheckResult(false, "skipped: Windows creates at most one restore point per 24 hours, and one already exists");
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            // Windows Sandbox and some editions have no System Restore, and its errors may have no message.
            var reason = ex is ManagementException { ErrorCode: var error } ? $"{error}" : ex.Message.Trim();
            return new CheckResult(false, $"skipped: System Restore is not available on this PC ({(reason.Length > 0 ? reason : ex.GetType().Name)})");
        }
    }

    private static long NewestSequence()
    {
        using var searcher = new ManagementObjectSearcher(Scope, "SELECT SequenceNumber FROM SystemRestore");
        return searcher.Get().Cast<ManagementBaseObject>()
            .Select(point => Convert.ToInt64(point["SequenceNumber"], System.Globalization.CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0)
            .Max();
    }
}
