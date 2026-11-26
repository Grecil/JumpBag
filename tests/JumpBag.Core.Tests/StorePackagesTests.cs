using JumpBag.Core.Insight;

namespace JumpBag.Core.Tests;

/// <summary>Store apps in the apps list, and their startup tasks in the startup list.</summary>
public sealed class StorePackagesTests
{
    private const string AppManifest = """
        <?xml version="1.0" encoding="utf-8"?>
        <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                 xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
                 xmlns:uap5="http://schemas.microsoft.com/appx/manifest/uap/windows10/5">
          <Properties>
            <DisplayName>ms-resource:AppName</DisplayName>
            <PublisherDisplayName>Contoso Ltd.</PublisherDisplayName>
          </Properties>
          <Applications>
            <Application Id="App">
              <uap:VisualElements DisplayName="Contoso" />
              <Extensions>
                <uap5:Extension Category="windows.startupTask">
                  <uap5:StartupTask TaskId="ContosoStartup" Enabled="true" DisplayName="Contoso helper" />
                </uap5:Extension>
              </Extensions>
            </Application>
          </Applications>
        </Package>
        """;

    [Fact]
    public void ReadsAnAppAndItsStartupTask()
    {
        var manifest = StorePackages.ParseManifest(AppManifest);

        Assert.False(manifest.Framework);
        Assert.True(manifest.HasStartEntry);
        Assert.Equal("Contoso Ltd.", manifest.Publisher);
        var task = Assert.Single(manifest.StartupTasks);
        Assert.Equal(("ContosoStartup", true), (task.TaskId, task.DefaultEnabled));
    }

    [Fact]
    public void FrameworksAndHiddenPackagesAreNotApps()
    {
        var framework = StorePackages.ParseManifest("""
            <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
              <Properties><DisplayName>Microsoft.VCLibs.140.00</DisplayName><Framework>true</Framework></Properties>
            </Package>
            """);
        var hidden = StorePackages.ParseManifest(AppManifest.Replace("DisplayName=\"Contoso\"", "DisplayName=\"Contoso\" AppListEntry=\"none\"", StringComparison.Ordinal));

        Assert.True(framework.Framework);
        Assert.False(hidden.HasStartEntry);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(1, true, false)] // turned off by the person in Settings or Task Manager
    [InlineData(2, false, true)]
    [InlineData(3, true, false)]
    [InlineData(4, false, true)]
    [InlineData(null, true, true)] // no choice recorded: the manifest's default
    [InlineData(null, false, false)]
    public void StartupStateFollowsWhatWindowsRecorded(int? state, bool defaultEnabled, bool enabled)
    {
        Assert.Equal(enabled, StorePackages.StateMeaning(state, defaultEnabled).Enabled);
    }

    [Theory]
    [InlineData("ms-resource:AppName", "@{Contoso.App_1.0.0.0_x64__abc?ms-resource://Contoso.App/Resources/AppName}")]
    [InlineData("ms-resource:Strings/Title", "@{Contoso.App_1.0.0.0_x64__abc?ms-resource://Contoso.App/Strings/Title}")]
    [InlineData("ms-resource://Contoso.App/Resources/Title", "@{Contoso.App_1.0.0.0_x64__abc?ms-resource://Contoso.App/Resources/Title}")]
    public void BuildsTheIndirectStringWindowsResolves(string value, string expected)
    {
        Assert.Equal(expected, StorePackages.IndirectFor(value, "Contoso.App_1.0.0.0_x64__abc", "Contoso.App"));
    }

    [Theory]
    [InlineData(@"\Microsoft\Windows", true)]
    [InlineData(@"\Microsoft\Windows\UpdateOrchestrator", true)]
    [InlineData(@"\Microsoft\Office", false)] // Office's own sign-in tasks count like any app's
    [InlineData(@"\Microsoft\WindowsAnything", false)]
    [InlineData(@"\", false)]
    public void OnlyWindowsOwnTasksAreLeftOut(string folder, bool windows)
    {
        Assert.Equal(windows, StartupCollector.IsWindowsTaskFolder(folder));
    }
}
