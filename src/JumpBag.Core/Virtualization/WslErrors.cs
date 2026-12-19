using System.Text.RegularExpressions;

namespace JumpBag.Core.Virtualization;

/// <summary>A known WSL error: what it means, its usual causes, the fixes, and what this PC shows about it.</summary>
public sealed record WslError(string Code, string Meaning, List<string> Causes, List<string> Fixes)
{
    public List<string> OnThisPc { get; init; } = [];
}

/// <summary>Known WSL install and startup errors, matched by code or message text.</summary>
public static partial class WslErrors
{
    private sealed record Known(string Code, Regex Pattern, string Meaning, string[] Causes, string[] Fixes);

    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Known[] Table =
    [
        new("0x80370102", new Regex(@"0x80370102|virtual machine could not be started because a required feature|HCS_E_HYPERV_NOT_INSTALLED", Options),
            "The WSL 2 virtual machine couldn't start because virtualization isn't available.",
            ["Virtualization (Intel VT-x or AMD SVM) is off in the firmware (UEFI/BIOS).", "The Virtual Machine Platform feature is off.", "The boot configuration stops the hypervisor (hypervisorlaunchtype off).", "Inside a virtual machine, nested virtualization isn't exposed.", "VMware older than 15.5.5 or VirtualBox older than 6 is holding virtualization."],
            ["Turn on virtualization in the firmware setup (the agent can't change firmware).", "wsl.feature.set feature=VirtualMachinePlatform state=on, then restart.", "If bcdedit /enum shows hypervisorlaunchtype Off, run bcdedit /set hypervisorlaunchtype auto from an elevated terminal and restart (a boot change: the agent says so and asks first).", "On a Hyper-V host: Set-VMProcessor -VMName <vm> -ExposeVirtualizationExtensions $true.", "Update VMware or VirtualBox."]),

        new("0x80370114", new Regex(@"0x80370114|operation could not be started because a required feature", Options),
            "WSL 2 couldn't start its virtual machine: a part of Windows it needs isn't enabled or is blocked.",
            ["The Virtual Machine Platform or Hyper-V features are off or half-installed.", "Exploit protection settings were changed for vmcompute.exe (the Hyper-V compute service), most often Control Flow Guard."],
            ["wsl.feature.set feature=VirtualMachinePlatform state=on, then restart.", "Windows Security > App & browser control > Exploit protection settings > Program settings > vmcompute.exe: set Control flow guard (CFG) back to not overridden (or remove the entry), then restart."]),

        new("0x8007019e", new Regex(@"0x8007019e", Options),
            "The Windows Subsystem for Linux feature isn't enabled.",
            ["The WSL optional feature is off, or a Windows update turned it off."],
            ["wsl --install --no-distribution, or wsl.feature.set feature=Microsoft-Windows-Subsystem-Linux state=on, then restart."]),

        new("0x80040154", new Regex(@"0x80040154", Options),
            "A WSL component isn't registered; usually the WSL feature was turned off by a Windows update.",
            ["The WSL optional feature is off."],
            ["Turn the WSL feature back on (wsl.feature.set feature=Microsoft-Windows-Subsystem-Linux state=on) and restart, then wsl --update."]),

        new("0x800701bc", new Regex(@"0x800701bc|0x1bc\b|requires an update to its kernel", Options),
            "WSL 2's Linux kernel is missing or out of date.",
            ["The old WSL built into Windows without its kernel package.", "A non-English display language hides the real message (it says 0x1bc)."],
            ["wsl --update (wsl.update), then wsl --shutdown."]),

        new("0x80070422", new Regex(@"0x80070422|service cannot be started.*disabled", Options),
            "The WSL service is disabled.",
            ["WSLService (or LxssManager on older WSL) was set to Disabled, often by a tuning tool."],
            ["Set the service back to Automatic: services.start-type.set name=WSLService start_type=Automatic."]),

        new("0x8000ffff", new Regex(@"0x8000ffff|catastrophic failure|E_UNEXPECTED", Options),
            "An unexpected failure inside WSL; there's no single cause.",
            ["WSL's service or virtual machine got into a bad state.", "An outdated WSL.", "Damaged Windows files."],
            ["wsl --shutdown (wsl.shutdown) and try again.", "wsl --update (wsl.update).", "Restart the PC.", "Repair Windows: DISM RestoreHealth, then SFC (the repair pack)."]),

        new("MountVhd/ERROR_FILE_NOT_FOUND", new Regex(@"Mount(Vhd|Disk)\b.*ERROR_FILE_NOT_FOUND|Failed to attach disk.*cannot find the file|ext4\.vhdx.*(cannot find|not found)", Options),
            "A distro's virtual disk (ext4.vhdx) isn't where WSL expects it.",
            ["The disk file was deleted or moved (by hand, a cleanup tool, or uninstalling the distro's app).", "Docker Desktop was removed or reset and left its distros registered."],
            ["If the file was moved, move it back, or register it in its new place: wsl --import-in-place <name> <path to ext4.vhdx>.", "If it's gone, remove the broken registration: wsl.distro.forget name=<distro>. It can't be undone, but the distro's files are already gone.", "For Docker Desktop's distros, restart or reset Docker Desktop and it recreates them."]),

        new("MountVhd/ERROR_SHARING_VIOLATION", new Regex(@"ERROR_SHARING_VIOLATION|vhdx is currently in use|being used by another process", Options),
            "The distro's virtual disk is open in another program.",
            ["The VHDX is attached in Disk Management or Explorer, or held by backup, antivirus or sync software (OneDrive)."],
            ["wsl --shutdown, detach the disk where it's attached, and keep distros out of synced folders."]),

        new("virtual disk system limitation", new Regex(@"virtual disk system limitation", Options),
            "The distro's folder is compressed or encrypted, which virtual disks don't support.",
            ["NTFS compression or EFS encryption on the folder holding ext4.vhdx."],
            ["Clear \"Compress contents\" and \"Encrypt contents\" in the folder's Properties > Advanced."]),

        new("0x80070003", new Regex(@"0x80070003", Options),
            "WSL couldn't find a path while installing; on older WSL, distros had to be on the system drive.",
            ["The Store installs apps to another drive (Settings > System > Storage > Where new content is saved)."],
            ["Save new apps to C:, install, then move the distro with wsl.distro.move."]),

        new("0x80040306", new Regex(@"0x80040306", Options),
            "The legacy console doesn't support WSL.",
            ["\"Use legacy console\" is on in the console's properties."],
            ["Open Command Prompt, right-click the title bar > Properties, untick \"Use legacy console\"."]),

        new("no installed distributions", new Regex(@"has no installed distributions", Options),
            "WSL is installed but there's no Linux distribution yet.",
            ["No distro was installed, or it was installed under another account (or the built-in Administrator)."],
            ["wsl --install -d Ubuntu (wsl --list --online lists the others)."]),
    ];

    /// <summary>The known errors that appear in pasted text (a code, or the message).</summary>
    public static List<WslError> Match(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];
        return Table.Where(k => k.Pattern.IsMatch(text))
            .Select(k => new WslError(k.Code, k.Meaning, [.. k.Causes], [.. k.Fixes]))
            .ToList();
    }

    /// <summary>Codes in the table, for tests and documentation.</summary>
    public static IEnumerable<string> Codes => Table.Select(k => k.Code);
}
