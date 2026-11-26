using JumpBag.Core.Insight;
using JumpBag.Core.Settings;

namespace JumpBag.Core.Tests;

/// <summary>Managed Windows Update: when repairs get a warning, and what it says.</summary>
public sealed class UpdateManagementTests
{
    private const string Policies = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string Au = Policies + @"\AU";
    private const string Servicing = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Servicing";

    private static UpdateManagement From(params (string Path, string Name, object Value)[] values) =>
        UpdateManagement.Read((path, name) => values.FirstOrDefault(v => v.Path == path && v.Name == name).Value);

    [Fact]
    public void AnUnmanagedPcGetsNoWarning()
    {
        var updates = From();

        Assert.False(updates.Managed);
        Assert.Null(updates.UpdateRepairWarning());
        Assert.Null(updates.ComponentRepairWarning());
        Assert.Empty(RepairCollector.ManagedUpdateFindings(updates));
    }

    [Fact]
    public void WsusWithoutTheRepairPolicyWarnsThatDismWillLikelyFail()
    {
        var updates = From((Au, "UseWUServer", 1), (Policies, "WUServer", "http://wsus.example:8530"));

        Assert.True(updates.Wsus);
        Assert.True(updates.RepairLikelyBlocked);
        Assert.Contains("0x800f081f", updates.ComponentRepairWarning(), StringComparison.Ordinal);
        Assert.Contains("WSUS", updates.UpdateRepairWarning(), StringComparison.Ordinal);
        Assert.Equal(2, RepairCollector.ManagedUpdateFindings(updates).Count);
    }

    [Fact]
    public void AWsusServerThatIsntInUseIsntManagement() =>
        Assert.False(From((Au, "UseWUServer", 0), (Policies, "WUServer", "http://wsus.example:8530")).Managed);

    [Theory]
    [InlineData("RepairContentServerSource", 2)] // the policy lets repair download from Windows Update
    [InlineData("LocalSourcePath", "wim:\\\\server\\share\\install.wim:1")] // or names another source
    public void TheRepairPolicyLetsDismWork(string name, object value)
    {
        var updates = From((Au, "UseWUServer", 1), (Policies, "WUServer", "http://wsus.example:8530"), (Servicing, name, value));

        Assert.False(updates.RepairLikelyBlocked);
        Assert.DoesNotContain("0x800f081f", updates.ComponentRepairWarning(), StringComparison.Ordinal); // still the general warning
        Assert.NotNull(updates.ComponentRepairWarning());
    }

    [Fact]
    public void NeverDownloadingRepairContentBlocksDismEvenWithoutWsus() =>
        Assert.True(From((Servicing, "UseWindowsUpdate", 2)).RepairLikelyBlocked);

    [Theory]
    [InlineData("DeferQualityUpdatesPeriodInDays", 7)]
    [InlineData("TargetReleaseVersionInfo", "24H2")]
    public void WindowsUpdateForBusinessIsManagement(string name, object value)
    {
        var updates = From((Policies, name, value));

        Assert.True(updates.ForBusiness);
        Assert.False(updates.RepairLikelyBlocked); // updates still come from Windows Update
        Assert.Contains("Windows Update for Business", updates.UpdateRepairWarning(), StringComparison.Ordinal);
    }

    [Fact]
    public void AutomaticUpdatesOffByPolicyIsManagement() =>
        Assert.Contains("turned off by policy", From((Au, "NoAutoUpdate", 1)).UpdateRepairWarning(), StringComparison.Ordinal);
}
