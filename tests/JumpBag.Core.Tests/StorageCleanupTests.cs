using JumpBag.Core.Packs;
using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>The storage pack's cleanup targets. Nothing is deleted.</summary>
public sealed class StorageCleanupTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "agent-storage-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(scratch, recursive: true);
        }
        catch (IOException)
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

    [Fact]
    public void EveryDeveloperCacheResolvesInsideTheProfile()
    {
        var action = ActionCatalog.Load(Packs()).Find("storage.dev-cache.clear")!;
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        using var session = new ScriptSession();

        foreach (var cache in action.Manifest.Params["cache"].Values!)
        {
            var folder = Assert.IsType<string>(session.Invoke(Path.Combine(action.ActionsDirectory, "storage.ps1"), "Resolve-DevCache", new Dictionary<string, object?> { ["cache"] = cache }, action.Manifest.Commands).Last());
            Assert.StartsWith(profile + Path.DirectorySeparatorChar, folder, StringComparison.OrdinalIgnoreCase);
            Assert.NotEqual(profile, folder.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void TheDiskReportNamesTheCacheActionOnlyForFoldersItClears()
    {
        var action = ActionCatalog.Load(Packs()).Find("storage.dev-cache.clear")!;
        using var session = new ScriptSession();
        var named = JumpBag.Core.Insight.DiskUsageCollector.KnownLocations(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
            .Where(l => l.Hint?.Contains("storage.dev-cache.clear", StringComparison.Ordinal) == true).ToList();

        Assert.NotEmpty(named);
        foreach (var location in named)
        {
            var cache = location.Hint!.Split("cache=")[1].TrimEnd('.');
            Assert.Contains(cache, action.Manifest.Params["cache"].Values!);
            Assert.Equal(location.Path, Assert.IsType<string>(session.Invoke(Path.Combine(action.ActionsDirectory, "storage.ps1"), "Resolve-DevCache", new Dictionary<string, object?> { ["cache"] = cache }, action.Manifest.Commands).Last()), ignoreCase: true);
        }
    }

    [Fact]
    public void OnlyCategoriesWorthLosingAreOffered()
    {
        var categories = ActionCatalog.Load(Packs()).Find("storage.disk-cleanup.run")!.Manifest.Params["category"].Values!;

        // These hold the user's files, File History, rollback drivers, or what Reset this PC needs.
        foreach (var kept in new[] { "DownloadsFolder", "User file versions", "Device Driver Packages", "Windows ESD installation files", "Recycle Bin" })
            Assert.DoesNotContain(kept, categories);
    }

    [Fact]
    public void OfferedCategoriesExistInWindows()
    {
        using var caches = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches");
        if (caches is null)
            return;
        var present = caches.GetSubKeyNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var categories = ActionCatalog.Load(Packs()).Find("storage.disk-cleanup.run")!.Manifest.Params["category"].Values!;

        // Most are on every Windows 10/11 PC; a few appear only after an upgrade or with certain features.
        Assert.True(categories.Count(present.Contains) >= categories.Count - 3, string.Join(", ", categories.Where(c => !present.Contains(c))));
    }

    [Fact]
    public void TheAppCacheActionOffersExactlyTheCatalog()
    {
        var values = ActionCatalog.Load(Packs()).Find("storage.app-cache.clear")!.Manifest.Params["app"].Values!;

        Assert.Equal(JumpBag.Core.Insight.FolderKinds.Catalog.Select(c => c.Id), values);
    }

    [Theory]
    [InlineData("storage.dev-cache.clear", "cache=npm")]
    [InlineData("storage.disk-cleanup.run", "category=Update Cleanup")]
    [InlineData("storage.disk-cleanup.run", "category=Windows Defender")]
    [InlineData("storage.storage-sense.enable", "")]
    [InlineData("storage.app-cache.clear", "app=nvidia")]
    public void NewActionsPlanCleanly(string actionId, string raw)
    {
        var parameters = raw.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var engine = new TransactionEngine(ActionCatalog.Load(Packs()), new Journal(Path.Combine(scratch, "journal")), TestEngineOptions.Safe(new EngineOptions { IsElevated = () => true }));

        var plan = engine.Plan(actionId, parameters);

        Assert.True(plan.CanRun, string.Join(" ", plan.Problems));
    }
}
