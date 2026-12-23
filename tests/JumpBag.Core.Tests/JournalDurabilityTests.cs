using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>Damaged journal entries (truncated, empty, zero-filled) block changes with clear advice and resolve cleanly.</summary>
public sealed class JournalDurabilityTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "jumpbag-journal-durability", Guid.NewGuid().ToString("N"));
    private string JournalDir => Path.Combine(root, "journal");

    public JournalDurabilityTests() => Directory.CreateDirectory(JournalDir);

    public void Dispose()
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private void WriteDamagedEntry(string id, byte[] content, bool withMarker = true)
    {
        File.WriteAllBytes(Path.Combine(JournalDir, id + ".json"), content);
        if (withMarker)
        {
            Directory.CreateDirectory(Path.Combine(JournalDir, "open"));
            File.WriteAllText(Path.Combine(JournalDir, "open", id), "");
        }
    }

    private TransactionEngine EmptyEngine(Journal journal)
    {
        var packs = Path.Combine(root, "packs");
        Directory.CreateDirectory(packs);
        return new TransactionEngine(ActionCatalog.Load(packs), journal, TestEngineOptions.Safe());
    }

    [Theory]
    [InlineData("truncated")]
    [InlineData("empty")]
    [InlineData("zeros")]
    public void DamagedEntryBlocksAsInterruptedWithClearMessage(string kind)
    {
        var bytes = kind switch
        {
            "truncated" => "{\"id\":\"bad-1\",\"outcome\":\"applying"u8.ToArray(),
            "empty" => [],
            "zeros" => new byte[128],
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        WriteDamagedEntry("bad-1", bytes);
        var journal = new Journal(JournalDir);

        var interrupted = journal.MarkInterrupted();

        var entry = Assert.Single(interrupted);
        Assert.Equal("bad-1", entry.Id);
        Assert.Equal(Outcomes.Interrupted, entry.Outcome);
        Assert.Contains("damaged", entry.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("jumpbag journal resolve bad-1", entry.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("jumpbag undo", entry.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEntryThatCantBeWrittenLeavesNoMarker()
    {
        var journal = new Journal(JournalDir);
        var entry = new JournalEntry { Id = "full-1", ActionId = "demo.flag.set", Outcome = Outcomes.Applying };
        Directory.CreateDirectory(Path.Combine(JournalDir, entry.Id + ".json")); // a folder where the entry goes: the write fails, as on a full disk

        Assert.ThrowsAny<IOException>(() => journal.Save(entry));

        Assert.Empty(journal.MarkInterrupted());
    }

    [Fact]
    public void AMarkerThatCantBeDeletedDoesntHideWhyTheEntryWasntWritten()
    {
        var journal = new Journal(JournalDir);
        var entry = new JournalEntry { Id = "full-2", ActionId = "demo.flag.set", Outcome = Outcomes.Applying };
        var blocked = Path.Combine(JournalDir, entry.Id + ".json");
        Directory.CreateDirectory(blocked);
        var open = Directory.CreateDirectory(Path.Combine(JournalDir, "open"));
        var before = open.GetAccessControl();
        var denied = open.GetAccessControl();
        var you = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        denied.AddAccessRule(new(you, System.Security.AccessControl.FileSystemRights.DeleteSubdirectoriesAndFiles, System.Security.AccessControl.AccessControlType.Deny));
        denied.AddAccessRule(new(you, System.Security.AccessControl.FileSystemRights.Delete, System.Security.AccessControl.InheritanceFlags.ObjectInherit,
            System.Security.AccessControl.PropagationFlags.InheritOnly, System.Security.AccessControl.AccessControlType.Deny));
        open.SetAccessControl(denied);
        try
        {
            var ex = Assert.ThrowsAny<Exception>(() => journal.Save(entry));

            Assert.True(File.Exists(Path.Combine(open.FullName, entry.Id))); // the delete did fail
            Assert.DoesNotContain(Path.Combine("open", entry.Id), ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            before.SetAccessRuleProtection(false, false);
            open.SetAccessControl(before);
            denied = open.GetAccessControl();
            denied.PurgeAccessRules(you);
            open.SetAccessControl(denied);
        }
    }

    [Fact]
    public void ResolveMovesDamagedFileAsideAndRemovesMarker()
    {
        var original = "{\"id\":\"bad-2\",\"broken"u8.ToArray();
        WriteDamagedEntry("bad-2", original);
        var journal = new Journal(JournalDir);
        var engine = EmptyEngine(journal);

        var resolved = engine.ResolveInterrupted("bad-2");

        Assert.Equal(Outcomes.InterruptedResolved, resolved.Outcome);
        Assert.False(File.Exists(Path.Combine(JournalDir, "bad-2.json")));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(JournalDir, "bad-2.json.damaged")));
        Assert.False(File.Exists(Path.Combine(JournalDir, "open", "bad-2")));
        Assert.Empty(journal.MarkInterrupted());
    }

    [Fact]
    public void ResolveLeavesOtherFilesInTheFolderAlone()
    {
        File.WriteAllText(Path.Combine(JournalDir, "BOOT-TRIAL.json"), "{\"trial\":\"{x}\"}");
        var engine = EmptyEngine(new Journal(JournalDir));

        Assert.Throws<EngineException>(() => engine.ResolveInterrupted("BOOT-TRIAL"));

        Assert.True(File.Exists(Path.Combine(JournalDir, "BOOT-TRIAL.json")));
    }

    [Fact]
    public void LoadGivesClearEngineExceptionOnDamagedEntry()
    {
        WriteDamagedEntry("bad-3", "{not json"u8.ToArray());
        var journal = new Journal(JournalDir);

        var ex = Assert.Throws<EngineException>(() => journal.Load("bad-3"));

        Assert.Contains("damaged", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("jumpbag journal resolve bad-3", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ListAndSinceSkipDamagedEntriesWithoutCrashing()
    {
        var journal = new Journal(JournalDir);
        journal.Save(new JournalEntry { Id = "good-1", ActionId = "demo.a", Started = DateTimeOffset.UtcNow, Outcome = Outcomes.Committed });
        WriteDamagedEntry("bad-4", new byte[64], withMarker: false);

        Assert.Equal(["good-1"], journal.List(10).Select(e => e.Id));
        Assert.Equal(["good-1"], journal.Since(DateTimeOffset.UtcNow.AddMinutes(-5)).Select(e => e.Id));
    }

    [Fact]
    public void MarkerWithoutJsonFileCountsAsDamagedAndCanBeResolved()
    {
        Directory.CreateDirectory(Path.Combine(JournalDir, "open"));
        File.WriteAllText(Path.Combine(JournalDir, "open", "gone-1"), "");
        var journal = new Journal(JournalDir);
        var engine = EmptyEngine(journal);

        var interrupted = journal.MarkInterrupted();

        var entry = Assert.Single(interrupted);
        Assert.Equal("gone-1", entry.Id);
        Assert.Contains("damaged", entry.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("jumpbag journal resolve gone-1", entry.Error, StringComparison.Ordinal);

        engine.ResolveInterrupted("gone-1");
        Assert.False(File.Exists(Path.Combine(JournalDir, "open", "gone-1")));
        Assert.Empty(journal.MarkInterrupted());
    }

    [Fact]
    public void StaleMarkerForFinishedEntryIsRemoved()
    {
        var journal = new Journal(JournalDir);
        journal.Save(new JournalEntry { Id = "done-1", ActionId = "demo.a", Started = DateTimeOffset.UtcNow, Outcome = Outcomes.Committed });
        Directory.CreateDirectory(Path.Combine(JournalDir, "open"));
        File.WriteAllText(Path.Combine(JournalDir, "open", "done-1"), "");

        Assert.Empty(journal.MarkInterrupted());
        Assert.False(File.Exists(Path.Combine(JournalDir, "open", "done-1")));
    }

    [Fact]
    public void CliReportsDamagedEntryClearlyForListShowAndResolve()
    {
        var dll = FindCliDll();
        WriteDamagedEntry("bad-cli", "{\"broken"u8.ToArray());

        var listed = ProcessRunner.Run("dotnet", [dll, "journal", "--journal", JournalDir], TimeSpan.FromSeconds(30))!;
        Assert.Equal(0, listed.ExitCode);
        Assert.Contains("damaged", listed.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"jumpbag journal --journal \"{JournalDir}\" resolve bad-cli", listed.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("jumpbag undo", listed.Output, StringComparison.Ordinal);

        var shown = ProcessRunner.Run("dotnet", [dll, "journal", "bad-cli", "--journal", JournalDir], TimeSpan.FromSeconds(30))!;
        Assert.Equal(1, shown.ExitCode);
        Assert.Contains("damaged", shown.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"jumpbag journal --journal \"{JournalDir}\" resolve bad-cli", shown.Error, StringComparison.Ordinal);

        var resolved = ProcessRunner.Run("dotnet", [dll, "journal", "resolve", "bad-cli", "--journal", JournalDir], TimeSpan.FromSeconds(30))!;
        Assert.Equal(0, resolved.ExitCode);
        Assert.True(File.Exists(Path.Combine(JournalDir, "bad-cli.json.damaged")));
        Assert.False(File.Exists(Path.Combine(JournalDir, "open", "bad-cli")));
    }

    [Theory]
    [InlineData("findings", "--nope")]
    [InlineData("boot", "status", "--nope")]
    [InlineData("boot", "settle", "--nope")]
    [InlineData("watcher", "scan", "--days", "abc")]
    public void ACommandRefusesAnOptionItDoesNotKnow(params string[] command)
    {
        var dll = FindCliDll();

        var refused = ProcessRunner.Run("dotnet", [dll, .. command], TimeSpan.FromSeconds(30))!;
        Assert.Equal(2, refused.ExitCode);
        Assert.Contains("Unknown command", refused.Error, StringComparison.Ordinal);
    }

    internal static string FindCliDll()
    {
        return Path.Combine(Repo.Root, "src", "JumpBag.Cli", "bin", new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name, "net10.0-windows", "jumpbag.dll");
    }
}
