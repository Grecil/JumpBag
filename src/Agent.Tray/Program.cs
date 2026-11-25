namespace Agent.Tray;

/// <summary>
/// The watcher's tray icon for the signed-in user. It reads the findings the AgentWatcher service writes
/// and shows them; it changes nothing and needs no administrator rights.
/// </summary>
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // One per user session.
        using var single = new Mutex(initiallyOwned: true, @"Local\AgentWatcherTray", out var first);
        if (!first)
            return;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayContext());
    }
}
