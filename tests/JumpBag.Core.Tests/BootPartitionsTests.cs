using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>Windows RE and the partitions around booting: what fails updates with 0x80070643 or "couldn't update the system reserved partition".</summary>
public sealed class BootPartitionsTests
{
    private const string Efi = "{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}";
    private const string Recovery = "{de94bba4-06d1-4d40-a16a-bfd50179d6ac}";
    private const string Basic = "{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}";
    private const long MB = 1024 * 1024;

    private const string ReAgent = """
        <?xml version='1.0' encoding='utf-8'?>
        <WindowsRE version="2.0">
          <WinreLocation path="\Recovery\WindowsRE" id="0" offset="510012686336" guid="{d9f1c0cf-9cf1-4a8b-95cb-0d7a396238db}"/>
          <InstallState state="1"/>
        </WindowsRE>
        """;

    [Fact]
    public void ReadsWhetherWinReIsOnAndWhereItLives()
    {
        var config = BootPartitions.ParseConfig(ReAgent)!;

        Assert.True(config.Enabled);
        Assert.Equal(510012686336, config.Offset);
        Assert.False(BootPartitions.ParseConfig(ReAgent.Replace("state=\"1\"", "state=\"0\"", StringComparison.Ordinal))!.Enabled);
    }

    private static RecoveryEnvironment Layout(long efiFree, long recoveryFree, bool winReOn = true) =>
        BootPartitions.DescribeForTests(
            BootPartitions.ParseConfig(winReOn ? ReAgent : ReAgent.Replace("state=\"1\"", "state=\"0\"", StringComparison.Ordinal)),
            [
                (0, 1, 1048576, 260 * MB, Efi, null, false, [@"\\?\Volume{a}\"], efiFree),
                (0, 3, 290455552, 200_000 * MB, Basic, null, false, [@"C:\"], 20_000 * MB),
                (0, 5, 510012686336, 600 * MB, Recovery, null, false, [@"\\?\Volume{b}\"], recoveryFree),
            ]);

    [Fact]
    public void FindsTheRecoveryPartitionHoldingWinRe()
    {
        var recovery = Layout(efiFree: 200 * MB, recoveryFree: 400 * MB);

        Assert.Equal("recovery partition", recovery.WinReOn);
        Assert.Equal(2, recovery.Partitions.Count); // the Windows partition isn't one of them
        Assert.True(recovery.Partitions.Single(p => p.Partition == 5).HoldsWinRe);
        Assert.Empty(BootPartitions.Findings(recovery));
    }

    [Fact]
    public void ExplainsA80070643FromAFullRecoveryPartition()
    {
        var finding = Assert.Single(BootPartitions.Findings(Layout(efiFree: 200 * MB, recoveryFree: 90 * MB)));

        Assert.Contains("0x80070643", finding, StringComparison.Ordinal);
        Assert.Contains("KB5028997", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void ExplainsAFullEfiPartition()
    {
        var finding = Assert.Single(BootPartitions.Findings(Layout(efiFree: 5 * MB, recoveryFree: 400 * MB)));

        Assert.Contains("system reserved partition", finding, StringComparison.Ordinal);
    }

    [Fact]
    public void SaysWhenWinReIsOff()
    {
        Assert.Contains(BootPartitions.Findings(Layout(200 * MB, 400 * MB, winReOn: false)), f => f.Contains("reagentc /enable", StringComparison.Ordinal));
    }

    [Fact]
    public void WinReOnTheWindowsPartitionNeedsNoRoomCheck()
    {
        var recovery = BootPartitions.DescribeForTests(
            BootPartitions.ParseConfig(ReAgent.Replace("510012686336", "290455552", StringComparison.Ordinal)),
            [(0, 3, 290455552, 200_000 * MB, Basic, null, false, [@"C:\"], 1 * MB)]);

        Assert.Equal("the Windows partition", recovery.WinReOn);
        Assert.Empty(BootPartitions.Findings(recovery));
    }

    [Fact]
    public void RecognisesMbrRecoveryAndSystemReservedPartitions()
    {
        var recovery = BootPartitions.DescribeForTests(null,
        [
            (0, 1, 1048576, 500 * MB, null, 0x07, true, [@"\\?\Volume{c}\"], 10 * MB),
            (0, 3, 600 * MB, 650 * MB, null, 0x27, false, [], null),
        ]);

        Assert.Equal(["System Reserved partition", "recovery partition"], recovery.Partitions.Select(p => p.Role));
        Assert.Single(BootPartitions.Findings(recovery)); // System Reserved with 10 MB free
    }
}
