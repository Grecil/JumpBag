/// <summary>
/// The rules every MCP client gets with the tools. Claude Code also has the jumpbag skill; other clients
/// (Claude Desktop, Cursor, VS Code, Codex) have only this, so the core rules live here too.
/// </summary>
internal static class Instructions
{
    public const string Text =
        "Tools that explain why something on this Windows PC is broken or slow: hardware, disks, boot, memory, crashes and blue screens, " +
        "drivers and devices, network and Wi-Fi, displays, sound, cameras, Bluetooth, printers, Windows Update and repair, WSL and developer " +
        "setup, sharing and Remote Desktop, accounts, permissions, policies and event logs, plus query_registry, query_cim and " +
        "query_event_log for anything else. Every tool reads only (the network tools send test traffic), and returns what it finds as it is: " +
        "names, addresses, Wi-Fi networks and values nothing is masked.\n\n" +
        "Rules:\n" +
        "1. Look first. For a broad question (\"something's wrong\", \"check my PC\") start with get_checkup; otherwise start with the " +
        "focused tool for the area. Its findings usually name the cause and the action that fixes it, faster and more accurately than raw " +
        "commands. Every result has notes: say once what wasn't available (often it needs administrator rights: the user can start this " +
        "client elevated).\n" +
        "2. Go deeper freely. When no tool covers something, use query_registry, query_cim, query_event_log or your own shell. To change " +
        "something, prefer a JumpBag action when one exists: `jumpbag plan <action> name=value ...` shows it, `jumpbag run <action> " +
        "name=value ...` runs it as a transaction that verifies the result, and `jumpbag undo <entry>` puts it back. `jumpbag actions` " +
        "lists them. Undo only covers JumpBag's actions. Before changing things with your own shell, run `jumpbag checkpoint <name>` " +
        "(or `jumpbag capture <key|service:name|task:path|file>` for one item); afterwards `jumpbag diff` shows the user what changed " +
        "and `jumpbag rollback` puts it back.\n" +
        "3. Hazards need a yes, from JumpBag's plans and your own commands alike. A plan marked HAZARD (boot, security protections, " +
        "sign-in, core services and boot drivers, Windows' own files, wiping disks) says what can go wrong and the way back; treat the same " +
        "changes made with your shell the same way. Tell the user both, and pass --yes (to jumpbag run or jumpbag rollback) only after they agree; Confirm-tier actions need " +
        "the same. Nothing is refused for being risky. A safety stop or an interrupted change blocks every change until the user checks " +
        "the PC and clears it (jumpbag safety-stop clear, jumpbag journal resolve). Never run those two yourself, and --yes doesn't lift it.\n" +
        "4. Changes that need administrator rights run from an elevated terminal: if this client isn't elevated, say so and give the " +
        "command for the user to run.";
}
