using System.Text;
using JumpBag.Core.Watcher;

namespace JumpBag.Tray;

/// <summary>The findings, newest first (new ones in bold), with the selected one's explanation, evidence and next step.</summary>
internal sealed class FindingsForm : Form
{
    private readonly ListView list = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        MultiSelect = false,
        HideSelection = false,
    };

    private readonly TextBox details = new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        BorderStyle = BorderStyle.None,
    };

    private readonly Button copy = new() { Text = "Copy for Claude", AutoSize = true, Enabled = false };
    private readonly Button markSeen = new() { Text = "Mark as seen", AutoSize = true, Enabled = false };
    private readonly Button markAll = new() { Text = "Mark all as seen", AutoSize = true };
    private readonly Label status = new() { AutoSize = true, Padding = new Padding(0, 8, 0, 0) };
    private readonly Action<IEnumerable<string>> onSeen;
    private List<Finding> shown = [];
    private Font? boldFont;

    public FindingsForm(Action<IEnumerable<string>> onSeen)
    {
        this.onSeen = onSeen;
        Text = "JumpBag watcher findings";
        Size = new Size(900, 600);
        MinimumSize = new Size(600, 400);
        StartPosition = FormStartPosition.CenterScreen;
        Font = SystemFonts.MessageBoxFont ?? Font;

        list.Columns.Add("Severity", 80);
        list.Columns.Add("When", 130);
        list.Columns.Add("Finding", 600);
        list.SelectedIndexChanged += (_, _) => ShowSelected();

        var split = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, SplitterDistance = 220 };
        split.Panel1.Controls.Add(list);
        split.Panel2.Controls.Add(details);
        split.Panel2.Padding = new Padding(8);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8), FlowDirection = FlowDirection.LeftToRight };
        buttons.Controls.AddRange([copy, markSeen, markAll, status]);

        copy.Click += (_, _) =>
        {
            if (Selected() is { } finding)
            {
                Clipboard.SetText(FindingsView.PromptFor(finding));
                status.Text = "Copied. Paste it into Claude.";
            }
        };
        markSeen.Click += (_, _) =>
        {
            if (Selected() is { } finding)
                onSeen([finding.Key]);
        };
        markAll.Click += (_, _) => onSeen(shown.Select(f => f.Key));

        Controls.Add(split);
        Controls.Add(buttons);
    }

    /// <summary>Hidden on close rather than destroyed, so reopening is instant.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            boldFont?.Dispose();
        base.Dispose(disposing);
    }

    public void Show(List<Finding> findings, IReadOnlySet<string> seen, string? select = null)
    {
        var keep = select ?? Selected()?.Key;
        shown = findings.OrderByDescending(f => f.Time).ToList();
        list.BeginUpdate();
        list.Items.Clear();
        if (boldFont is null || boldFont.FontFamily.Name != list.Font.FontFamily.Name || boldFont.Size != list.Font.Size)
        {
            boldFont?.Dispose();
            boldFont = new Font(list.Font, FontStyle.Bold);
        }
        foreach (var finding in shown)
        {
            var item = new ListViewItem([Capitalize(finding.Severity), finding.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), finding.Title]) { Tag = finding };
            if (!seen.Contains(finding.Key))
                item.Font = boldFont;
            item.ForeColor = finding.Severity switch { "critical" => Color.Firebrick, "warning" => Color.DarkGoldenrod, _ => list.ForeColor };
            list.Items.Add(item);
            if (finding.Key == keep)
                item.Selected = true;
        }

        if (list.SelectedItems.Count == 0 && list.Items.Count > 0)
            list.Items[0].Selected = true;
        list.EndUpdate();
        markAll.Enabled = shown.Any(f => !seen.Contains(f.Key));
        status.Text = shown.Count == 0 ? (WatcherScan.ServiceInstalled() ? "Nothing found yet." : "The watcher service isn't installed: run jumpbag setup --service as administrator.") : "";
        ShowSelected();
        if (!Visible)
            Show();
    }

    private Finding? Selected() => list.SelectedItems.Count > 0 ? list.SelectedItems[0].Tag as Finding : null;

    private void ShowSelected()
    {
        var finding = Selected();
        copy.Enabled = markSeen.Enabled = finding is not null;
        if (finding is null)
        {
            details.Text = "";
            return;
        }

        var text = new StringBuilder();
        text.AppendLine(finding.Title).AppendLine();
        text.AppendLine(finding.Explanation);
        if (finding.Evidence.Count > 0)
        {
            text.AppendLine().AppendLine("Evidence:");
            foreach (var line in finding.Evidence)
                text.Append("  - ").AppendLine(line);
        }

        if (finding.Next is { Length: > 0 } next)
            text.AppendLine().Append("Next: ").AppendLine(next);
        text.AppendLine().Append("Rule: ").Append(finding.Rule).Append(" (").Append(finding.Pack).Append(" pack)");
        details.Text = text.ToString().Replace("\n", Environment.NewLine, StringComparison.Ordinal).Replace("\r\r", "\r", StringComparison.Ordinal);
    }

    private static string Capitalize(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
