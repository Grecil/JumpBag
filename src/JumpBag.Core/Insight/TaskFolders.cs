using System.Runtime.InteropServices;

namespace JumpBag.Core.Insight;

/// <summary>Reads Task Scheduler's folders, which programs change at any moment: an updater replaces its tasks as it runs.</summary>
internal static class TaskFolders
{
    private const int IncludeHidden = 1;
    private const int Attempts = 3;

    /// <summary>
    /// Hands over every task in a folder and the folders in it. One that can't be read never hides the others.
    /// </summary>
    /// <param name="folderObject">An ITaskFolder.</param>
    /// <param name="each">Gets each IRegisteredTask. A task it can't read is left out.</param>
    /// <param name="problem">Gets the path of a folder that couldn't be read, and why.</param>
    /// <param name="skip">Folders to leave out, by path, with what's in them.</param>
    public static void Walk(object folderObject, Action<object> each, Action<string, Exception> problem, Func<string, bool>? skip = null)
    {
        dynamic folder = folderObject;
        string path = folder.Path;
        if (skip?.Invoke(path) == true)
            return;

        foreach (var task in List(() => folder.GetTasks(IncludeHidden)))
        {
            try
            {
                each(task);
            }
            catch (Exception ex) when (IsUnreadable(ex))
            {
            }
        }

        foreach (var child in List(() => folder.GetFolders(0)))
            Walk(child, each, problem, skip);

        List<object> List(Func<dynamic> read)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var items = read();
                    int count = items.Count;
                    var list = new List<object>(count);
                    for (var i = 1; i <= count; i++)
                        list.Add(items[i]);
                    return list;
                }
                catch (FileNotFoundException) when (attempt < Attempts)
                {
                    // A task or folder went away while Windows made the list. The next list is without it.
                }
                catch (Exception ex) when (IsUnreadable(ex))
                {
                    problem(path, ex);
                    return [];
                }
            }
        }
    }

    /// <summary>What Task Scheduler answers for what it can't read. .NET turns some of its codes into exceptions of their own.</summary>
    private static bool IsUnreadable(Exception ex) => ex is COMException or UnauthorizedAccessException or IOException;
}
