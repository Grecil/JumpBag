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
        "query_event_log for anything else. The tools read only (the network tools and get_checkup send test traffic), except start_session, end_session " +
        "and exec (rule 4). They return what they find as it is: " +
        "names, addresses, Wi-Fi networks and values nothing is masked.\n\n" +
        "Rules:\n" +
        "1. Look first. For a broad question (\"something's wrong\", \"check my PC\") start with get_checkup; otherwise start with the " +
        "focused tool for the area. Its problems (what is broken now) and findings usually name the cause and the action that fixes it, faster and more accurately than raw " +
        "commands. Every result has notes: say once what wasn't available (often it needs administrator rights: rule 4).\n" +
        "2. Go deeper freely. When no tool covers something, use query_registry, query_cim, query_event_log or your own shell. To change " +
        "something, prefer a JumpBag action when one exists. The `jumpbag` CLI is on PATH (its full path is " +
        "%LOCALAPPDATA%\\JumpBag\\current\\jumpbag.exe): `jumpbag plan <action> name=value ...` shows an action, `jumpbag run <action> " +
        "name=value ...` runs it as a transaction that verifies the result, and `jumpbag undo <entry>` puts it back. `jumpbag actions` " +
        "lists them. Run `jumpbag undo <entry>` without --yes first. If something changed the state after JumpBag did, undo stops, " +
        "shows the difference and changes nothing. If a later JumpBag change did it, undo that change first. `jumpbag journal` lists " +
        "the later JumpBag changes. The same holds for `jumpbag undo --since <entry>`. Run it without --yes first. If something else " +
        "changed the state, it shows the differences and changes nothing. --yes puts the old state back anyway and saves what it " +
        "replaced in the journal. Pass it only after the user agrees. Undo only covers JumpBag's actions. Before changing things with " +
        "your own shell, run `jumpbag checkpoint <name>` (or `jumpbag capture <key|service:name|task:path|file>` for one item); " +
        "afterwards `jumpbag diff` shows the user what changed and `jumpbag rollback` puts it back.\n" +
        "3. Hazards need a yes, from JumpBag's plans and your own commands alike. A plan marked HAZARD (boot, security protections, " +
        "sign-in, core services and boot drivers, Windows' own files, wiping disks, deleting files or backups) says what can go wrong and the way back; treat the same " +
        "changes made with your shell the same way. Tell the user both, and pass --yes (to jumpbag run, undo or rollback) only after they agree. Confirm-tier actions need " +
        "the same. Nothing is refused for being risky. A safety stop or an interrupted change blocks every change until the user checks " +
        "the PC and clears it (jumpbag safety-stop clear, jumpbag journal resolve). Never run those two yourself, and --yes doesn't lift it.\n" +
        "4. Administrator rights come from a session. `jumpbag session start` (or the start_session tool) shows the user one UAC prompt: " +
        "tell them it's coming, and never try to answer it. Then `jumpbag exec -- <program> <arguments>` (or the exec tool) runs commands " +
        "with those rights. Most of JumpBag's own commands use the session by themselves. `jumpbag network`, `drivers fix`, `watcher scan` " +
        "and `setup` don't. Run `jumpbag network capture` through `jumpbag exec`. The fixers and setup need an elevated terminal for admin " +
        "changes. exec refuses the hazards " +
        "it recognizes until the user agrees (--yes, or approved = true). It can't recognize them all, so name any other hazard to the user " +
        "yourself before you run it. It runs nothing during a safety stop. JumpBag's own read-only commands " +
        "that use the session still run then, to look. The session takes a checkpoint first: " +
        "show `jumpbag diff` against it when you're done. session_status shows it, end_session ends it. If this client is already " +
        "elevated, no session is needed.";
}
