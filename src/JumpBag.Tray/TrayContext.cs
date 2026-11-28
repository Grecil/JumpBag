using System.Drawing.Drawing2D;
using JumpBag.Core.Watcher;

namespace JumpBag.Tray;

/// <summary>
/// The tray icon: a dot coloured by the worst finding the user hasn't seen, a notification when the
/// service writes a new one, and a menu. It wakes only when findings.json changes; no timers.
/// </summary>
internal sealed class TrayContext : ApplicationContext
{
    private static readonly string SeenFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "tray-seen.json");

    private readonly NotifyIcon icon;
    private readonly FileSystemWatcher? watcher;
    private readonly SynchronizationContext ui;
    private readonly HashSet<string> seen;
    private readonly HashSet<string> notified;
    private readonly Dictionary<string, Icon> icons = [];
    private List<Finding> findings = [];
    private FindingsForm? form;

    public TrayContext()
    {
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        seen = FindingsView.LoadSeen(SeenFile);
        findings = WatchStore.ReadFindings(WatchStore.DefaultFolder);
        notified = findings.Select(f => f.Key).ToHashSet(); // already there at start: one summary, not one each

        icon = new NotifyIcon { Visible = true, ContextMenuStrip = new ContextMenuStrip() };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                ShowFindings();
        };
        icon.BalloonTipClicked += (_, _) => ShowFindings();
        icon.ContextMenuStrip.Opening += (_, _) => BuildMenu();
        Refresh();

        var unseen = FindingsView.Unseen(findings, seen).ToList();
        if (unseen.Count > 0)
            Notify(unseen.Count == 1 ? unseen[0].Title : $"{unseen.Count} findings you haven't looked at", unseen.Count == 1 ? Short(unseen[0].Explanation) : "Click to see them.", unseen[0].Severity);

        if (Directory.Exists(WatchStore.DefaultFolder))
        {
            watcher = new FileSystemWatcher(WatchStore.DefaultFolder, "findings.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            // The service replaces the file atomically (rename), so both events mean "new findings".
            watcher.Changed += (_, _) => ui.Post(_ => Reload(), null);
            watcher.Renamed += (_, _) => ui.Post(_ => Reload(), null);
            watcher.Created += (_, _) => ui.Post(_ => Reload(), null);
            watcher.EnableRaisingEvents = true;
        }
    }

    private void Reload()
    {
        findings = WatchStore.ReadFindings(WatchStore.DefaultFolder);
        var fresh = findings.Where(f => notified.Add(f.Key)).OrderByDescending(f => f.Time).ToList();
        Refresh();
        form?.Show(findings, seen);
        if (fresh.Count == 1)
            Notify(fresh[0].Title, Short(fresh[0].Explanation), fresh[0].Severity);
        else if (fresh.Count > 1)
            Notify($"{fresh.Count} new findings", "Click to see them.", fresh.Any(f => f.Severity == "critical") ? "critical" : "warning");
    }

    private void Refresh()
    {
        var state = FindingsView.State(findings, seen);
        icon.Icon = IconFor(state);
        icon.Text = FindingsView.Tooltip(findings, seen, WatcherScan.ServiceInstalled());
    }

    private void Notify(string title, string text, string severity)
    {
        var tip = severity switch { "critical" => ToolTipIcon.Error, "warning" => ToolTipIcon.Warning, _ => ToolTipIcon.Info };
        icon.ShowBalloonTip(10_000, title, text, tip);
    }

    private static string Short(string text) => text.Length > 200 ? text[..197] + "..." : text;

    private void BuildMenu()
    {
        var menu = icon.ContextMenuStrip!;
        menu.Items.Clear();
        var unseen = FindingsView.Unseen(findings, seen).ToList();
        menu.Items.Add(new ToolStripMenuItem(unseen.Count == 0 ? "Nothing new" : $"{unseen.Count} new finding(s)") { Enabled = false });
        foreach (var finding in unseen.Take(5))
        {
            var item = new ToolStripMenuItem($"{finding.Time.ToLocalTime():MMM d}  {finding.Title}");
            item.Click += (_, _) => ShowFindings(finding.Key);
            menu.Items.Add(item);
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Show all findings", null, (_, _) => ShowFindings());
        var markAll = menu.Items.Add("Mark all as seen", null, (_, _) => MarkSeen(findings.Select(f => f.Key)));
        markAll.Enabled = unseen.Count > 0;
        if (!WatcherScan.ServiceInstalled())
            menu.Items.Add(new ToolStripMenuItem("The watcher service isn't installed (install.ps1 -Service)") { Enabled = false });

        // The administrator session, while one is open: who has it, and how long is left.
        if (OpenSession() is { } session)
        {
            menu.Items.Add(new ToolStripSeparator());
            var left = session.Expires - DateTimeOffset.Now;
            menu.Items.Add(new ToolStripMenuItem($"Admin session for {session.Agent}: {Math.Max(0, (int)left.TotalMinutes)} min left") { Enabled = false });
            menu.Items.Add("End the admin session", null, (_, _) => EndSession());
        }

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => ExitThread());
    }

    private sealed record SessionInfo(DateTimeOffset Expires, string Agent);

    /// <summary>The session the broker describes in session.json, if one is open (its broker still running).</summary>
    private static SessionInfo? OpenSession()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "session.json");
        try
        {
            if (!File.Exists(path))
                return null;
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (root.GetProperty("state").GetString() != "ready" || !root.TryGetProperty("brokerPid", out var pid))
                return null;
            using var broker = System.Diagnostics.Process.GetProcessById(pid.GetInt32());
            // The id may belong to another process by now: the broker's start time says whether it's still the one.
            if (broker.HasExited || !root.TryGetProperty("brokerStarted", out var started)
                || Math.Abs((broker.StartTime.ToUniversalTime() - started.GetDateTime().ToUniversalTime()).TotalSeconds) > 1)
                return null;
            var agent = root.TryGetProperty("agent", out var a) && a.TryGetProperty("name", out var name) ? name.GetString() ?? "the agent" : "the agent";
            return new SessionInfo(root.GetProperty("expires").GetDateTimeOffset(), agent);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Ends it through the installed CLI, as `jumpbag session end` would.</summary>
    private static void EndSession()
    {
        var cli = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "jumpbag.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "cli", "jumpbag.exe"),
        }.FirstOrDefault(File.Exists);
        if (cli is null)
            return;
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(cli, "session end") { UseShellExecute = false, CreateNoWindow = true });
        process?.WaitForExit(10_000);
    }

    private void ShowFindings(string? select = null)
    {
        if (form is null || form.IsDisposed)
        {
            form = new FindingsForm(keys => MarkSeen(keys));
        }

        form.Show(findings, seen, select);
        form.Activate();
    }

    private void MarkSeen(IEnumerable<string> keys)
    {
        foreach (var key in keys)
            seen.Add(key);
        FindingsView.SaveSeen(SeenFile, seen, findings);
        Refresh();
        form?.Show(findings, seen);
    }

    /// <summary>A filled dot drawn at runtime, so the repository carries no image files.</summary>
    private Icon IconFor(string state)
    {
        if (icons.TryGetValue(state, out var cached))
            return cached;
        var color = state switch
        {
            "critical" => Color.FromArgb(0xD1, 0x34, 0x38),
            "warning" => Color.FromArgb(0xE8, 0xA3, 0x17),
            "info" => Color.FromArgb(0x3A, 0x86, 0xD6),
            _ => Color.FromArgb(0x2E, 0xA0, 0x43),
        };
        using var bitmap = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var fill = new SolidBrush(color);
            using var ring = new Pen(Color.FromArgb(220, 255, 255, 255), 3);
            g.FillEllipse(fill, 3, 3, 26, 26);
            g.DrawEllipse(ring, 3, 3, 26, 26);
        }

        var handle = bitmap.GetHicon();
        var made = (Icon)Icon.FromHandle(handle).Clone();
        DestroyIcon(handle);
        icons[state] = made;
        return made;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            watcher?.Dispose();
            icon.Visible = false;
            icon.Dispose();
            form?.Dispose();
            foreach (var made in icons.Values)
                made.Dispose();
        }

        base.Dispose(disposing);
    }
}
