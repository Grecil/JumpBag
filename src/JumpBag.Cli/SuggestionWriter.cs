using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Adds the folders this command was given (--journal, --packs, --checkpoints) to every command it suggests, such as
/// 'jumpbag undo 2026...': without them the suggestion would look in the default folders. Done here, on the way out,
/// because the engine's messages are also saved in the journal, where the reader's own options apply.
/// </summary>
internal sealed partial class SuggestionWriter(TextWriter inner, string forActions, string forCheckpoints, string forRecipes) : TextWriter
{
    private readonly TextWriter inner = inner;

    /// <summary>Where to print what is quoted, such as a recipe's script or a command in the journal: that has to stay as it is.</summary>
    public static TextWriter AsIs(TextWriter writer) => (writer as SuggestionWriter)?.inner ?? writer;

    public override Encoding Encoding => inner.Encoding;

    public static TextWriter For(string[] args, TextWriter writer)
    {
        // JSON is for programs. exec's arguments belong to the program it runs.
        if (args.Contains("--json") || args is ["exec", ..])
            return writer;

        string Option(string name)
        {
            if (Array.IndexOf(args, name) is not (>= 0 and var i) || i + 1 >= args.Length)
                return "";
            var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[i + 1]));
            return $" {name} \"{path}{(path.EndsWith('\\') ? "\\" : "")}\""; // C:\ keeps its backslash, which would escape the quote
        }

        var (journal, packs, checkpoints) = (Option("--journal"), Option("--packs"), Option("--checkpoints"));
        return (journal + packs + checkpoints).Length == 0 ? writer : new SuggestionWriter(writer, journal + packs, journal + checkpoints, journal + packs + checkpoints);
    }

    public override void Write(char value) => inner.Write(value);

    public override void Write(string? value) => inner.Write(Add(value));

    public override void WriteLine(string? value) => inner.WriteLine(Add(value));

    public override void Flush() => inner.Flush();

    private string? Add(string? text) =>
        text is null ? null : Suggested().Replace(text, m => m.Value + (m.Groups["checkpoint"].Success ? forCheckpoints : m.Groups["recipe"].Success ? forRecipes : forActions));

    /// <summary>A command to run is quoted or follows a colon; elsewhere the words only name the command.</summary>
    [GeneratedRegex(@"(?<='|(?<!Usage): )jumpbag ((?<checkpoint>rollback|diff|checkpoint)|(?<recipe>recipe (show|drift|apply))|undo|run|journal|safety-stop|actions)\b")]
    private static partial Regex Suggested();
}
