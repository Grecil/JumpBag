using JumpBag.Core.Packs;

namespace JumpBag.Engine;

public sealed record CatalogAction(string PackName, string PackDirectory, string ManifestPath, ActionManifest Manifest)
{
    public string ActionsDirectory => Path.Combine(PackDirectory, "actions");

    public string Id => Manifest.Id;
}

/// <summary>The actions the engine may run: only those from packs that pass validation.</summary>
public sealed class ActionCatalog
{
    private readonly Dictionary<string, CatalogAction> actions;

    private ActionCatalog(Dictionary<string, CatalogAction> actions, List<string> problems)
    {
        this.actions = actions;
        Problems = problems;
    }

    public IReadOnlyCollection<CatalogAction> Actions => actions.Values;

    /// <summary>Packs that were skipped, and why.</summary>
    public IReadOnlyList<string> Problems { get; }

    public CatalogAction? Find(string id) => actions.GetValueOrDefault(id);

    /// <summary>The actions of one pack, without validating it (callers validate first).</summary>
    public static List<CatalogAction> LoadActions(string packDir, string packName)
    {
        var result = new List<CatalogAction>();
        var actionsDir = Path.Combine(packDir, "actions");
        if (!Directory.Exists(actionsDir))
            return result;

        foreach (var file in Directory.GetFiles(actionsDir, "*.yaml").Order(StringComparer.Ordinal))
        {
            var manifest = YamlLoader.Load<ActionManifest>(file, []);
            if (manifest is null)
                continue;

            manifest.Normalize();
            result.Add(new CatalogAction(packName, packDir, file, manifest));
        }

        return result;
    }

    public static ActionCatalog Load(string packsRoot)
    {
        var actions = new Dictionary<string, CatalogAction>(StringComparer.Ordinal);
        var problems = new List<string>();

        if (!Directory.Exists(packsRoot))
        {
            problems.Add($"Packs folder not found: {packsRoot}");
            return new ActionCatalog(actions, problems);
        }

        foreach (var packDir in Directory.GetDirectories(packsRoot).Order(StringComparer.Ordinal))
        {
            if (!File.Exists(Path.Combine(packDir, "pack.yaml")))
                continue;

            // A pack that fails the safety checklist is never loaded, not even partly. Round-trip coverage is
            // how a pack is tested, not whether it's safe to run: 'jumpbag pack validate' (CI) enforces it.
            var report = PackValidator.Validate(packDir);
            var errors = report.Issues.Count(i => i.Severity == Severity.Error && !i.Code.StartsWith("roundtrip.", StringComparison.Ordinal));
            if (errors > 0)
            {
                problems.Add($"Pack '{report.PackName ?? Path.GetFileName(packDir)}' was skipped: it fails validation ({errors} errors). Run 'jumpbag pack validate'.");
                continue;
            }

            foreach (var action in LoadActions(packDir, report.PackName!))
                actions[action.Id] = action;
        }

        return new ActionCatalog(actions, problems);
    }
}
