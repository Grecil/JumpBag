using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Adds the folders this command was given (--journal, --packs, --checkpoints) to every command it suggests, such as
/// 'jumpbag undo 2026...': without them the suggestion would look in the default folders. Done here, on the way out,
/// because the engine's messages are also saved in the journal, where the reader's own options apply.
/// </summary>
internal sealed partial class SuggestionWriter(TextWriter inner, string forActions, string forCheckpoints) : TextWriter
{
    public override Encoding Encoding => inner.Encoding;

    public static TextWriter For(string[] args, TextWriter writer)
    {
        // JSON is for programs. exec's arguments belong to the program it runs.
        if (args.Contains("--json") || args is ["exec", ..])
            return writer;

        string Option(string name) =>
            Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? $" {name} \"{Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[i + 1]))}\"" : "";
        var journal = Option("--journal");
        var (forActions, forCheckpoints) = (journal + Option("--packs"), journal + Option("--checkpoints"));
        return forActions.Length + forCheckpoints.Length == 0 ? writer : new SuggestionWriter(writer, forActions, forCheckpoints);
    }

    public override void Write(char value) => inner.Write(value);

    public override void Write(string? value) => inner.Write(Add(value));

    public override void WriteLine(string? value) => inner.WriteLine(Add(value));

    public override void Flush() => inner.Flush();

    private string? Add(string? text) =>
        text is null ? null : Suggested().Replace(text, m => m.Value + (m.Groups["checkpoint"].Success ? forCheckpoints : forActions));

    /// <summary>A command to run is quoted or follows a colon; elsewhere the words only name the command.</summary>
    [GeneratedRegex(@"(?<='|(?<!Usage): )jumpbag ((?<checkpoint>rollback|diff|checkpoint)|undo|run|journal|safety-stop)\b")]
    private static partial Regex Suggested();
}
