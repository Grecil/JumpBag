using JumpBag.Core.Checkup;

namespace JumpBag.Core.Tests;

/// <summary>Which release counts as a newer JumpBag.</summary>
public sealed class UpdateCheckTests
{
    [Theory]
    [InlineData("0.1.0-beta.4", "0.1.0-beta.10")] // by number, not by text
    [InlineData("0.1.0-beta.10", "0.1.0")]
    [InlineData("0.1.0", "0.2.0-beta.1")]
    [InlineData("0.9.0", "0.10.0")]
    public void OrdersVersions(string older, string newer)
    {
        Assert.True(UpdateCheck.Compare(older, newer) < 0);
        Assert.True(UpdateCheck.Compare(newer, older) > 0);
        Assert.Equal(0, UpdateCheck.Compare(older, older));
    }

    [Theory]
    [InlineData("0.1.0-beta.4", "0.2.0-beta.1")]
    [InlineData("0.2.0-beta.1", null)]
    [InlineData("0.2.0", null)] // a build of the next version
    [InlineData("0.1.0-alpha.1", "0.2.0-beta.1")]
    [InlineData("0.0.9", "0.1.0")] // a stable version isn't sent to a beta
    public void NamesTheNewestRelease(string current, string? newer) =>
        Assert.Equal(newer, UpdateCheck.Newer("""[{"tag_name":"v0.1.0-beta.10"},{"tag_name":"v0.2.0-beta.1"},{"tag_name":"v0.1.0"},{"tag_name":"v9.9.9-x y"},{"tag_name":"nightly"},{"tag_name":null}]""", current));
}
