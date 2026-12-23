using System.ComponentModel;
using JumpBag.Core.Insight;
using JumpBag.Core.Settings;
using ModelContextProtocol.Server;

namespace JumpBag.Mcp;

/// <summary>Read-only user folders and OneDrive backup tool.</summary>
[McpServerToolType]
public static class FolderTools
{
    [McpServerTool(Name = "get_user_folders", Title = "User folders and OneDrive backup", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Where Desktop, Documents, Pictures, Music, Videos and Downloads live (in the user folder, in OneDrive, or elsewhere), whether each exists and how many items it holds at the top level (counts only, no file names); OneDrive's state: installed (desktop or Store app), running, which accounts are set up (personal, work or school, with each one's e-mail address) and whether Windows has a sync folder registered for it; and old local folders still holding items after their folder moved. Findings explain folders in OneDrive that aren't backed up (OneDrive signed out or removed), OneDrive not running, folders pointing at a location that's gone, files stranded in an old local folder, and main folders OneDrive doesn't back up. Answers \"my desktop files disappeared\" and \"is my stuff backed up?\". Nothing is changed.")]
    public static string GetUserFolders() => InsightJson.Serialize(UserFoldersCollector.Collect());

    [McpServerTool(Name = "get_file_locks", Title = "What has a file open", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Which programs have a file open, or any file under a folder, for \"the file is in use\", \"open in another program\" and folders that can't be deleted, moved or renamed: each program's name, process ID and kind (app, service, File Explorer, console or background program, critical Windows process), and how to free the file. It closes nothing. A folder is checked up to 5,000 files, which can take half a minute. A program that only works inside a folder, such as a terminal, doesn't show up.")]
    public static string GetFileLocks([Description("Full path of the file or folder.")] string path) =>
        InsightJson.Serialize(FileLocksCollector.Collect(path));
}
