using System.Security.AccessControl;
using JumpBag.Core.Accounts;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>get_permissions, and taking ownership of a scratch folder owned by "another PC" and undoing it exactly.</summary>
public sealed class PermissionsTests : IDisposable
{
    private const string ForeignOwner = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-permissions-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(scratch) && JumpBag.Core.Insight.Elevation.IsElevated())
            {
                // Give the tree back to us so it can be deleted, whatever a failed test left.
                foreach (var path in Directory.EnumerateFileSystemEntries(scratch, "*", SearchOption.AllDirectories).Prepend(scratch))
                    ItemSecurityCommand.Apply(path, $"O:{System.Security.Principal.WindowsIdentity.GetCurrent().User}D:(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;FA;;;{System.Security.Principal.WindowsIdentity.GetCurrent().User})");
            }

            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
        }
    }

    private static string Packs()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "JumpBag.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir!.FullName, "packs");
    }

    // Get-ItemSecurity's reading, which also works where administrators aren't allowed to read the permissions.
    private static List<string> Sddls(string root) =>
        Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Prepend(root).Order(StringComparer.OrdinalIgnoreCase)
            .Select(GetItemSecurityCommand.Read)
            .ToList();

    [Fact]
    public void SystemLocationsAndOtherProfilesAreHazards()
    {
        Assert.Equal("system-files", JumpBag.Core.Safety.Hazards.Path(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32"))?.Kind);
        Assert.Equal("system-files", JumpBag.Core.Safety.Hazards.Path(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles))?.Kind);
        var users = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))!;
        Assert.Equal("other-account", JumpBag.Core.Safety.Hazards.Path(Path.Combine(users, "someone-else-7c1e", "Documents"))?.Kind);
        Assert.Null(JumpBag.Core.Safety.Hazards.Path(Path.Combine(users, "Public", "Documents")));
        Assert.Null(JumpBag.Core.Safety.Hazards.Path(Path.GetTempPath()));
    }

    /// <summary>As a SID: SDDL writes well-known accounts as aliases (the built-in Administrator is "LA"), so it can't be compared with one.</summary>
    [Fact]
    public void AnOwnerIsReadAsASid()
    {
        Directory.CreateDirectory(scratch);
        var script = Path.Combine(scratch, "probe.ps1");
        File.WriteAllText(script, "function Probe { param([string] $Path) Get-ItemSecurity -Path $Path -Owner }");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        using var session = new ScriptSession();

        Assert.Equal("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", // TrustedInstaller
            Assert.Single(session.Invoke(script, "Probe", new Dictionary<string, object?> { ["Path"] = windows }, [])));
        Assert.Equal("S-1-5-18", // "SY" in SDDL
            Assert.Single(session.Invoke(script, "Probe", new Dictionary<string, object?> { ["Path"] = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData) }, [])));
    }

    [Fact]
    public void TakesOwnershipFromAnotherPcAndUndoesItExactly()
    {
        if (!JumpBag.Core.Insight.Elevation.IsElevated())
            return; // owners can only be set as administrator

        // An "old drive" folder: owned by an account this PC doesn't know; administrators and SYSTEM have access.
        var root = Path.Combine(scratch, "OldDrive");
        Directory.CreateDirectory(Path.Combine(root, "Photos"));
        File.WriteAllText(Path.Combine(root, "notes.txt"), "x");
        File.WriteAllText(Path.Combine(root, "Photos", "a.jpg"), "y");
        ItemSecurityCommand.Apply(root, $"O:{ForeignOwner}D:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;FA;;;{ForeignOwner})");
        foreach (var child in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
            ItemSecurityCommand.Apply(child, $"O:{ForeignOwner}D:");
        var before = Sddls(root);
        Assert.Equal("(unknown)", PermissionsCollector.Collect(root).OwnerUnknown ? "(unknown)" : "known");

        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe());
        var run = engine.Run("permissions.ownership.take", new Dictionary<string, string> { ["path"] = root }, new RunRequest { Approved = true });

        Assert.True(run.Outcome == Outcomes.Committed, string.Join("\n", run.Steps.Select(s => $"{s.Phase} {s.Name} {s.Ok}: {s.Detail}")));
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        Assert.All(Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Prepend(root), p => Assert.Equal(me, GetItemSecurityCommand.OwnerOf(p)));

        var undo = engine.Undo(run.Id, new RunRequest { Approved = true });

        Assert.Equal(Outcomes.Undone, undo.Outcome);
        Assert.Equal(before, Sddls(root));
    }

    [Fact]
    public void TakesFilesThatDontInheritOrThatAdministratorsCantOpen()
    {
        if (!JumpBag.Core.Insight.Elevation.IsElevated())
            return;

        // Files from another PC keep their own permissions: some name only the old account, some name no one.
        var root = Path.Combine(scratch, "OldDrive");
        Directory.CreateDirectory(Path.Combine(root, "Sub"));
        foreach (var file in new[] { "only-old-account.txt", "no-one.txt", Path.Combine("Sub", "inherits.txt") })
            File.WriteAllText(Path.Combine(root, file), "x");
        ItemSecurityCommand.Apply(root, $"O:{ForeignOwner}D:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;FA;;;{ForeignOwner})");
        ItemSecurityCommand.Apply(Path.Combine(root, "Sub"), $"O:{ForeignOwner}D:P(A;OICI;FA;;;BA)(A;OICI;FA;;;{ForeignOwner})");
        ItemSecurityCommand.Apply(Path.Combine(root, "Sub", "inherits.txt"), $"O:{ForeignOwner}D:");
        ItemSecurityCommand.Apply(Path.Combine(root, "only-old-account.txt"), $"O:{ForeignOwner}D:P(A;;FA;;;{ForeignOwner})");
        ItemSecurityCommand.Apply(Path.Combine(root, "no-one.txt"), "O:BAD:P");
        var before = Sddls(root);

        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe());
        var run = engine.Run("permissions.ownership.take", new Dictionary<string, string> { ["path"] = root }, new RunRequest { Approved = true });

        Assert.True(run.Outcome == Outcomes.Committed, string.Join("\n", run.Steps.Select(s => $"{s.Phase} {s.Name} {s.Ok}: {s.Detail}")));
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        Assert.All(Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Prepend(root),
            p => Assert.True(TestItemOwnershipCommand.Owns(p, me), $"{p}: {GetItemSecurityCommand.Read(p)}"));

        var undo = engine.Undo(run.Id, new RunRequest { Approved = true });

        Assert.Equal(Outcomes.Undone, undo.Outcome);
        Assert.Equal(before, Sddls(root));
    }

    [Fact]
    public void UndoesOwnershipWhenAFileWasDeletedSince()
    {
        if (!JumpBag.Core.Insight.Elevation.IsElevated())
            return;

        var root = Path.Combine(scratch, "OldDrive");
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "keep.txt"), "x");
        File.WriteAllText(Path.Combine(root, "gone.txt"), "y");
        ItemSecurityCommand.Apply(root, $"O:{ForeignOwner}D:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;FA;;;{ForeignOwner})");
        foreach (var child in Directory.EnumerateFileSystemEntries(root))
            ItemSecurityCommand.Apply(child, $"O:{ForeignOwner}D:");

        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe());
        var run = engine.Run("permissions.ownership.take", new Dictionary<string, string> { ["path"] = root }, new RunRequest { Approved = true });
        Assert.Equal(Outcomes.Committed, run.Outcome);

        File.Delete(Path.Combine(root, "gone.txt")); // the user tidies up before undoing
        File.WriteAllText(Path.Combine(root, "new.txt"), "z"); // and adds something

        var undo = engine.Undo(run.Id, new RunRequest { Approved = true });

        Assert.Equal(Outcomes.Undone, undo.Outcome);
        var rootAfter = new DirectoryInfo(root).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Access);
        var keepAfter = new FileInfo(Path.Combine(root, "keep.txt")).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Access);
        Assert.StartsWith($"O:{ForeignOwner}", rootAfter, StringComparison.Ordinal);
        Assert.StartsWith($"O:{ForeignOwner}", keepAfter, StringComparison.Ordinal);
    }

    [Fact]
    public void ASystemFolderIsNamedAsAHazardAndWaitsForApproval()
    {
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));
        var parameters = new Dictionary<string, string> { ["path"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp") };

        var plan = engine.Plan("permissions.ownership.take", parameters);
        Assert.True(plan.CanRun);
        Assert.Contains(plan.Hazards, h => h.Kind == "system-files");

        // Never approved here: it would change the real folder's owner.
        var run = engine.Run("permissions.ownership.take", parameters, new RunRequest());
        Assert.Equal(Outcomes.Refused, run.Outcome);
        Assert.Empty(run.Captured);
    }

    [Fact]
    public void ReportsOwnerAndRulesOfAFolder()
    {
        Directory.CreateDirectory(scratch);

        var report = PermissionsCollector.Collect(scratch);

        Assert.True(report.Exists && report.Folder && report.CanList);
        Assert.False(report.OwnerUnknown);
        Assert.NotEmpty(report.Rules);
    }

    [Fact]
    public void ExplainsAccessDeniedFromAnotherPc()
    {
        var report = new PermissionsReport { Path = @"D:\Old", Exists = true, Folder = true, Owner = ForeignOwner, OwnerUnknown = true, CanList = false };

        var finding = Assert.Single(PermissionsCollector.Findings(report));
        Assert.Contains(@"permissions.ownership.take path=""D:\Old""", finding, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0x10000000u, "full control (for new items)")]
    [InlineData(0xE0010000u, "modify (for new items)")]
    [InlineData(0xA0000000u, "read (for new items)")]
    public void TranslatesGenericRights(uint bits, string text) => Assert.Equal(text, PermissionsCollector.Rights(unchecked((FileSystemRights)(int)bits)));
}
