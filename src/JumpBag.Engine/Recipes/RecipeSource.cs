using System.Text.RegularExpressions;
using JumpBag.Core;

namespace JumpBag.Engine.Recipes;

/// <summary>Where a recipe was read from: its folder, and for a git repository the URL and the commit read.</summary>
public sealed record RecipeOrigin(Recipe Recipe, string Folder, string? Url = null, string? Commit = null)
{
    public string Describe => Url is null ? Folder : $"{Url} at {Commit?[..Math.Min(12, Commit.Length)]} (cloned in {Folder})";
}

/// <summary>
/// Finds a recipe: a folder holding recipe.yaml, the file itself, or a git URL. A git recipe is cloned under
/// %LOCALAPPDATA%\JumpBag\recipes. Only show fetches (the newest commit, printed in full); drift and apply read the
/// commit show fetched, so what runs is what was shown.
/// </summary>
public static partial class RecipeSource
{
    public static string CacheDirectory =>
        Environment.GetEnvironmentVariable("JUMPBAG_RECIPES") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JumpBag", "recipes");

    [GeneratedRegex(@"^(https?://|ssh://|git@|file://)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GitPrefix();

    /// <summary>True for a git URL rather than a path on this PC.</summary>
    public static bool IsGit(string source) =>
        !Directory.Exists(source) && !File.Exists(source) && (GitPrefix().IsMatch(source) || source.EndsWith(".git", StringComparison.OrdinalIgnoreCase));

    /// <summary>The folder a git URL is cloned into: its host and path, made safe for a folder name.</summary>
    public static string CloneFolder(string url)
    {
        var trimmed = GitPrefix().Replace(url.Trim(), "");
        if (trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^4];
        var name = Regex.Replace(trimmed.Replace(':', '/'), @"[^A-Za-z0-9._-]+", "_", RegexOptions.CultureInvariant).Trim('_', '.');
        if (name.Length == 0)
            name = "recipe";

        // A long URL keeps its end (the owner and repository), so the clone's own paths stay inside Windows' path limit.
        // Then, and when "_" in the name could stand for something else than a "/", a hash of the URL keeps two
        // repositories from sharing a folder.
        if (name.Length > 48 || Regex.IsMatch(trimmed, @"[^A-Za-z0-9.:/-]|:[0-9]", RegexOptions.CultureInvariant))
        {
            var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(trimmed)))[..8];
            name = (name.Length > 40 ? name[^40..].TrimStart('_', '.', '-') : name) + "-" + hash;
        }

        return Path.Combine(CacheDirectory, name);
    }

    /// <summary>
    /// The recipe at <paramref name="source"/>. For a git URL, <paramref name="fetch"/> clones it or pulls the newest
    /// commit; without it, the clone already here is read, and a URL never fetched is refused.
    /// </summary>
    public static RecipeOrigin Open(string source, bool fetch)
    {
        if (!IsGit(source))
        {
            var (recipe, folder) = Recipe.Load(source);
            return new RecipeOrigin(recipe, folder);
        }

        var clone = CloneFolder(source);
        var cloned = Directory.Exists(Path.Combine(clone, ".git"));
        if (fetch)
        {
            if (cloned)
                Git(["-C", clone, "pull", "--ff-only", "--quiet"], $"Couldn't update the recipe in {clone}");
            else
            {
                Directory.CreateDirectory(CacheDirectory);
                Git(["clone", "--depth", "1", "--quiet", "--", source, clone], $"Couldn't clone {source}");
            }
        }
        else if (!cloned)
        {
            throw new RecipeException($"{source} hasn't been fetched yet. Read it first with 'jumpbag recipe show {source}', which fetches it, so what runs is what was read. Nothing was changed.");
        }

        var commit = Git(["-C", clone, "rev-parse", "HEAD"], "Couldn't read the recipe's commit").Trim();
        var (loaded, loadedFolder) = Recipe.Load(clone);
        return new RecipeOrigin(loaded, loadedFolder, source, commit);
    }

    private static string Git(IEnumerable<string> arguments, string failure)
    {
        var notes = new List<string>();
        // No prompts: a private repository needs credentials git already has (a credential manager or an SSH key).
        var environment = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "never" };
        var result = ProcessRunner.Run("git", arguments, TimeSpan.FromMinutes(3), notes, environment: environment)
            ?? throw new RecipeException($"{failure}: git isn't installed or couldn't start ({string.Join(" ", notes)}). Install Git, or clone the recipe yourself and pass its folder.");
        if (!result.Succeeded)
            throw new RecipeException($"{failure}: {(result.TimedOut ? "git took too long" : (result.Error + result.Output).Trim())}");
        return result.Output;
    }
}
