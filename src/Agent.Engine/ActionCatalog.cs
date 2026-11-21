using Agent.Core.Packs;

namespace Agent.Engine;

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

            // A pack that fails the safety checklist is never loaded, not even partly.
            var report = PackValidator.Validate(packDir);
            if (report.HasErrors)
            {
                problems.Add($"Pack '{report.PackName ?? Path.GetFileName(packDir)}' was skipped: it fails validation ({report.Issues.Count(i => i.Severity == Severity.Error)} errors). Run 'agent pack validate'.");
                continue;
            }

            var actionsDir = Path.Combine(packDir, "actions");
            if (!Directory.Exists(actionsDir))
                continue;

            foreach (var file in Directory.GetFiles(actionsDir, "*.yaml").Order(StringComparer.Ordinal))
            {
                var manifest = YamlLoader.Load<ActionManifest>(file, []);
                if (manifest is null)
                    continue;

                manifest.Normalize();
                actions[manifest.Id] = new CatalogAction(report.PackName!, packDir, file, manifest);
            }
        }

        return new ActionCatalog(actions, problems);
    }
}
