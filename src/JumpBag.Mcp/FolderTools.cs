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
    [Description("Where Desktop, Documents, Pictures, Music, Videos and Downloads live (in the user folder, in OneDrive, or elsewhere), whether each exists and how many items it holds at the top level (counts only, no file names); OneDrive's state: installed (desktop or Store app), running, which kinds of account are set up (personal, work or school; e-mail addresses are never read) and whether Windows has a sync folder registered for it; and old local folders still holding items after their folder moved. Findings explain folders in OneDrive that aren't backed up (OneDrive signed out or removed), OneDrive not running, folders pointing at a location that's gone, files stranded in an old local folder, and main folders OneDrive doesn't back up. Answers \"my desktop files disappeared\" and \"is my stuff backed up?\". Nothing is changed.")]
    public static string GetUserFolders() => InsightJson.Serialize(UserFoldersCollector.Collect());
}
