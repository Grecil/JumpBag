using System.ComponentModel;
using System.Runtime.InteropServices;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>How a failure is put in the journal: the type is named when the message wasn't written for people.</summary>
public sealed class StepFailureTests
{
    [Fact]
    public void NamesTheTypeOnlyWhenTheMessageWasNotWrittenForPeople()
    {
        Assert.Equal("bad input", EngineException.Describe(new InvalidOperationException("bad input")));
        Assert.Equal("COMException: com broke", EngineException.Describe(new COMException("com broke")));
        Assert.Equal("Win32Exception: access denied", EngineException.Describe(new Win32Exception(5, "access denied")));
        Assert.Equal("TaskCanceledException: timed out", EngineException.Describe(new TaskCanceledException("timed out")));
    }

    [Fact]
    public void SaysWhatWentWrongInsideParallelWork() =>
        Assert.Equal("disk full COMException: com broke", EngineException.Describe(new AggregateException(new IOException("disk full"), new AggregateException(new COMException("com broke")))));

    [Theory]
    [InlineData("1.1.1.1,2606:4700:4700::1111,8.8.8.8", "1.1.1.1,8.8.8.8,2606:4700:4700::1111", true)] // Windows keeps two lists
    [InlineData("2606:4700:4700::1111,1.1.1.1", "1.1.1.1,2606:4700:4700::1111", true)]
    [InlineData("1.1.1.1,1.1.1.1", "1.1.1.1", true)]
    [InlineData("1.1.1.1,8.8.8.8", "8.8.8.8,1.1.1.1", false)] // the order within a family is the order of preference
    [InlineData("1.1.1.1", "1.1.1.1,2606:4700:4700::1111", false)]
    [InlineData("", "1.1.1.1", false)]
    [InlineData("", "", true)]
    public void ComparesDnsServersTheWayWindowsKeepsThem(string asked, string saved, bool same) =>
        Assert.Equal(same, StepRunner.SameDnsServers(saved.Split(',', StringSplitOptions.RemoveEmptyEntries), asked.Split(',', StringSplitOptions.RemoveEmptyEntries)));
}
