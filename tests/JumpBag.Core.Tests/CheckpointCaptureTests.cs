using JumpBag.Engine;
using JumpBag.Engine.Checkpoints;

namespace JumpBag.Core.Tests;

public sealed class CheckpointCaptureTests : IDisposable
{
    private const string CurrentSid = "S-1-5-21-1111111111-2222222222-3333333333-1001";
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "jumpbag-capture-tests", Guid.NewGuid().ToString("N"));
    private readonly TimeMachine machine;

    public CheckpointCaptureTests()
    {
        Directory.CreateDirectory(scratch);
        machine = new TimeMachine(
            new CheckpointStore(Path.Combine(scratch, "checkpoints")),
            new Journal(Path.Combine(scratch, "journal")))
        {
            IsElevated = () => false,
        };
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Theory]
    [InlineData(@"HKCR\.jumpbagtest\", new[] { @"HKLM\SOFTWARE\Classes\.jumpbagtest", @"HKCU\Software\Classes\.jumpbagtest" })]
    [InlineData(@"HKEY_CLASSES_ROOT:\.jumpbagtest", new[] { @"HKLM\SOFTWARE\Classes\.jumpbagtest", @"HKCU\Software\Classes\.jumpbagtest" })]
    [InlineData($@"HKU\{CurrentSid}\Software\MyApp", new[] { @"HKCU\Software\MyApp" })]
    [InlineData($@"Registry::HKEY_USERS\{CurrentSid}", new[] { "HKCU" })]
    [InlineData(@"HKLM:/SOFTWARE/MyApp", new[] { @"HKLM\SOFTWARE\MyApp" })]
    [InlineData(@"C:\Windows\System32\drivers\etc\hosts", null)]
    [InlineData("notes.txt", null)]
    public void KnowsWhichKeysARegistryPathStandsFor(string target, string[]? expected) =>
        Assert.Equal(expected, TimeMachine.RegistryKeysFor(target, CurrentSid));

    [Theory]
    [InlineData(@"HKU\S-1-5-18\Software")]
    [InlineData($@"HKU\{CurrentSid}_Classes\.txt")] // not below this account's key, only named like it
    [InlineData("HKU")]
    [InlineData(@"HKCC\System")]
    [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs\.txt")] // left out of every checkpoint
    public void RefusesAKeyNoCheckpointSaves(string target) =>
        Assert.Contains("Nothing was saved", Assert.Throws<EngineException>(() => TimeMachine.RegistryKeysFor(target, CurrentSid)).Message, StringComparison.Ordinal);

    [Fact]
    public void RefusesATaskNoCheckpointSaves()
    {
        Assert.Equal(@"\Vendor\MyTask", TimeMachine.TaskFor("Vendor/MyTask/"));
        Assert.Throws<EngineException>(() => TimeMachine.TaskFor(@"Microsoft\Windows\WindowsAI\ClickToDo\ModelCachingIdle"));
    }

    [Fact]
    public void ACaptureSaysWhatIsNotThereAndWhatRollbackWouldDo()
    {
        var key = $@"HKCU\Software\JumpBagTest-{Guid.NewGuid():N}\Missing";
        var service = $@"HKLM\SYSTEM\CurrentControlSet\Services\JumpBagNoSuchService-{Guid.NewGuid():N}";
        var folder = Directory.CreateDirectory(Path.Combine(scratch, "captured")).FullName; // not scratch: the store writes there meanwhile
        var file = Path.Combine(folder, "missing.txt");

        var info = machine.Create(new CheckpointRequest("missing", CheckpointKinds.Capture, ["registry", "files"],
            [key, service, @"HKCU\Software\Classes\Local Settings\Test", @"HKCU\Environment"], [file, folder]));

        Assert.Equal(4, info.Notes.Count);
        Assert.Contains(info.Notes, n => n.Contains(key, StringComparison.Ordinal) && n.Contains("rollback removes it", StringComparison.Ordinal));
        Assert.Contains(info.Notes, n => n.Contains(service, StringComparison.Ordinal) && n.Contains("rollback doesn't remove it", StringComparison.Ordinal));
        Assert.Contains(info.Notes, n => n.Contains("Local Settings", StringComparison.Ordinal) && n.Contains("isn't saved", StringComparison.Ordinal));
        Assert.Contains(info.Notes, n => n.Contains(file, StringComparison.Ordinal) && n.Contains("moves it into", StringComparison.Ordinal));
    }
}
