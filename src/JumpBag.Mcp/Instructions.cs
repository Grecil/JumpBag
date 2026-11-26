/// <summary>
/// The rules every MCP client gets with the tools. Claude Code also has the jumpbag skill; other clients
/// (Claude Desktop, Cursor, VS Code, Codex) have only this, so the core rules live here too.
/// </summary>
internal static class Instructions
{
    public const string Text =
        "Tools that explain why something on this Windows PC is broken or slow: hardware, disks, boot, memory, crashes and blue screens, " +
        "drivers and devices, network and Wi-Fi, displays, sound, cameras, Bluetooth, printers, Windows Update and repair, WSL and developer " +
        "setup, sharing and Remote Desktop, accounts, permissions, policies and event logs. Every tool is read-only; the network tools send " +
        "test traffic only.\n\n" +
        "Rules:\n" +
        "1. Look first. For a broad question (\"something's wrong\", \"check my PC\") start with get_checkup, then the area's tool for detail; otherwise call the read-only tool for the area before suggesting anything; its findings usually name the cause and the action " +
        "that fixes it. Don't guess from memory when a tool can tell. Every result has notes: say once what wasn't available (often it " +
        "needs administrator rights).\n" +
        "2. Change things only through jumpbag.exe actions, never with your own shell commands, registry edits or scripts. Show the plan " +
        "first with `jumpbag plan <action> name=value ...` (it changes nothing), say what changes and how it's undone, and get the user's " +
        "yes. Then `jumpbag run <action> name=value ...`. Every change is journaled; `jumpbag undo <entry>` restores it. `jumpbag actions` " +
        "lists the actions. Never weaken security (Defender, the firewall, UAC, Secure Boot, updates) to make something faster.\n" +
        "3. Approval happens at the desktop. When the JumpBag service is installed, `jumpbag run` and `jumpbag undo` open a Windows dialog for " +
        "every change that needs administrator rights and every Confirm-tier change, and wait up to 2 minutes. Tell the user a dialog " +
        "is waiting and what it shows. Never try to answer, move or close it, and never look for a way around it: a No or no answer " +
        "changes nothing. Without the service, pass --yes only after the user agreed.\n" +
        "4. Respect masking. <user>, <computer> and <email> are masked on purpose; don't try to unmask them. Wi-Fi network names and " +
        "hardware addresses are never collected.";
}
