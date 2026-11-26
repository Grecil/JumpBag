namespace JumpBag.Core.Setup;

/// <summary>File-system steps of jumpbag setup that are worth testing on their own.</summary>
public static class InstallLayout
{
    /// <summary>
    /// Makes <paramref name="link"/> a junction to <paramref name="target"/>. Re-pointing deletes only the junction,
    /// never what it points to, and works while a client runs the server through it. Junctions need no
    /// administrator rights or developer mode, unlike symbolic links.
    /// </summary>
    public static void PointJunction(string link, string target)
    {
        var info = new DirectoryInfo(link);
        if (info.Exists)
        {
            if (info.LinkTarget is null)
                throw new IOException($"{link} is a real folder, not the junction setup makes; remove it and run setup again.");
            info.Delete(); // the junction only
        }

        var made = ProcessRunner.RunSystem("cmd.exe", ["/d", "/c", "mklink", "/J", link, target], TimeSpan.FromSeconds(30));
        if (made is not { ExitCode: 0 })
            throw new IOException($"Couldn't create the junction {link} -> {target}: {made?.Output}{made?.Error}".TrimEnd());
    }

    /// <summary>A skill folder is ours when its SKILL.md names JumpBag; "windows" is a common name for a skill of one's own.</summary>
    public static bool IsOurSkill(string folder)
    {
        var file = Path.Combine(folder, "SKILL.md");
        return File.Exists(file) && File.ReadAllText(file).Contains("JumpBag", StringComparison.Ordinal);
    }

    /// <summary>
    /// Keeps a client's config as it was before JumpBag first touched it: the backup is written once and never
    /// overwritten, so a second run doesn't replace the original with JumpBag's own edit.
    /// </summary>
    public static void BackUpOnce(string file)
    {
        var backup = file + ".jumpbag-backup";
        if (!File.Exists(backup))
            File.Copy(file, backup);
    }
}
