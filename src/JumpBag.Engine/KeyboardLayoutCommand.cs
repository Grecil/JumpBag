using System.Collections;
using System.Globalization;
using System.Management.Automation;
using System.Text;
using System.Text.RegularExpressions;
using JumpBag.Engine.Checkpoints;
using Microsoft.Win32;

namespace JumpBag.Engine;

/// <summary>
/// Edit-KeyboardLayout: adds or removes one keyboard layout in the user's language list, or puts a saved
/// list back; List returns the list as it is. Windows' International module does the reading and writing. On Windows 10 it
/// doesn't work in PowerShell 7, so Windows PowerShell runs it there, which is slower. The order of languages
/// is never changed (the first is the preferred display language), and the last keyboard of the first
/// language, or the last keyboard overall, is never removed.
/// </summary>
[Cmdlet(VerbsData.Edit, "KeyboardLayout")]
[OutputType(typeof(string), typeof(Hashtable))]
public sealed partial class KeyboardLayoutCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    [ValidateSet("List", "Add", "Remove", "Restore")]
    public string Operation { get; set; } = "";

    /// <summary>The language the keyboard belongs to, such as en-US. For Add, the language is added if it isn't in the list.</summary>
    [Parameter]
    public string? Language { get; set; }

    /// <summary>The keyboard, as LANGID:KLID (0409:00020409). For Add, omit it to use the language's default keyboard.</summary>
    [Parameter]
    public string? Layout { get; set; }

    /// <summary>For Restore: the saved list, as language tags each with their keyboards in order.</summary>
    [Parameter]
    public object[]? Saved { get; set; }

    /// <summary>Work out the change and refuse it if it isn't allowed, without changing anything; returns true.</summary>
    [Parameter]
    public SwitchParameter Check { get; set; }

    [GeneratedRegex(@"^[0-9A-Fa-f]{4}:[0-9A-Fa-f]{8}$")]
    private static partial Regex LayoutPattern();

    [GeneratedRegex(@"^[0-9A-Fa-f]{4}:\{[0-9A-Fa-f-]{36}\}\{[0-9A-Fa-f-]{36}\}$")]
    private static partial Regex InputMethodPattern();

    /// <summary>A keyboard from a saved list: a layout, or an input method (IME) such as Japanese, kept as Windows wrote it.</summary>
    internal static string CheckSaved(string tip) =>
        InputMethodPattern().IsMatch(tip) ? tip : CheckLayout(tip);

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8}){0,3}$")]
    private static partial Regex TagPattern();

    internal static string CheckLayout(string? layout)
    {
        if (layout is null || !LayoutPattern().IsMatch(layout))
            throw new InvalidOperationException($"'{layout}' isn't a keyboard id. Keyboards look like 0409:00020409 (language:layout); get_everyday_settings find_layout=\"...\" lists them.");
        return layout.ToUpperInvariant();
    }

    internal static string CheckLanguage(string? tag)
    {
        if (tag is null || !TagPattern().IsMatch(tag))
            throw new InvalidOperationException($"'{tag}' isn't a language tag such as en-US or fr-FR.");
        try
        {
            var culture = CultureInfo.GetCultureInfo(tag, predefinedOnly: true);
            return culture.Name;
        }
        catch (CultureNotFoundException)
        {
            throw new InvalidOperationException($"Windows doesn't know the language '{tag}'.");
        }
    }

    /// <summary>True when Windows has the keyboard layout part of the id (the part after the colon).</summary>
    internal static bool LayoutInstalled(string layout)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Control\Keyboard Layouts\{layout[5..]}");
        return key is not null;
    }

    /// <summary>Windows renames some languages when it saves the list: ja-JP becomes ja, and zh-CN becomes zh-Hans-CN. keyboard.ps1 has the same rule.</summary>
    internal static bool SameLanguage(string a, string b)
    {
        string[] x = a.ToUpperInvariant().Split('-'), y = b.ToUpperInvariant().Split('-');
        return x[0] == y[0] && (x.All(y.Contains) || y.All(x.Contains));
    }

    /// <summary>Plans a change on a plain copy of the list: (tag, keyboards) in order. Throws when the change isn't allowed.</summary>
    internal static List<(string Tag, List<string> Layouts)> Plan(List<(string Tag, List<string> Layouts)> current, string operation, string? language, string? layout)
    {
        var list = current.Select(l => (l.Tag, Layouts: l.Layouts.ToList())).ToList();
        int Find(string tag) => list.FindIndex(l => l.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase)) is >= 0 and var exact ? exact : list.FindIndex(l => SameLanguage(l.Tag, tag));

        if (operation == "Add")
        {
            var tag = CheckLanguage(language);
            var id = layout is null ? null : CheckLayout(layout);
            var index = Find(tag);
            if (index < 0)
            {
                list.Add((tag, id is null ? [] : [id])); // [] means: Windows' default keyboard for the language
                return list;
            }

            if (id is null)
                throw new InvalidOperationException($"{tag} is already in the language list; name the keyboard to add to it.");
            if (list[index].Layouts.Contains(id, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{id} is already a keyboard for {tag}.");
            list[index].Layouts.Add(id);
            return list;
        }

        // Remove
        var target = CheckLayout(layout);
        var at = language is null
            ? list.FindIndex(l => l.Layouts.Contains(target, StringComparer.OrdinalIgnoreCase))
            : Find(CheckLanguage(language));
        if (at < 0 || !list[at].Layouts.Contains(target, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{target} isn't in the language list{(language is null ? "" : $" under {language}")}.");
        if (list.Sum(l => l.Layouts.Count) == 1)
            throw new InvalidOperationException("That is the only keyboard; Windows needs at least one.");

        list[at].Layouts.RemoveAll(l => l.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (list[at].Layouts.Count == 0)
        {
            if (at == 0)
                throw new InvalidOperationException($"{target} is the last keyboard of {list[0].Tag}, the preferred display language. Add another keyboard to it first.");
            list.RemoveAt(at); // a language with no keyboard leaves the list, as in Settings
        }

        return list;
    }

    private string RunScript(string script)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return string.Join('\n', InvokeCommand.InvokeScript(script));
        var result = AreaFile.PowerShell(script);
        return result is { Succeeded: true } ? result.Output : throw new InvalidOperationException($"Windows' language list couldn't be read or changed: {AreaFile.Failure(result)}");
    }

    private List<(string Tag, List<string> Layouts)> Current() =>
        RunScript("$list = Get-WinUserLanguageList; foreach ($l in $list) { \"$($l.LanguageTag)=$($l.InputMethodTips -join ',')\" }")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split('=', 2))
            .Select(parts => (parts[0], parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries).ToList()))
            .ToList();

    /// <summary>Rebuilds the list in the wanted order, keeping each existing language's own settings. No layouts means Windows' default keyboard.</summary>
    internal static string SetScript(List<(string Tag, List<string> Layouts)> wanted)
    {
        var script = new StringBuilder("$have = @{}; $list = Get-WinUserLanguageList; foreach ($l in $list) { $have[$l.LanguageTag] = $l }; ");
        script.Append(CultureInfo.InvariantCulture, $"$new = New-WinUserLanguageList {AreaFile.Quote(wanted[0].Tag)}; $new.Clear(); ");
        foreach (var (tag, layouts) in wanted)
        {
            script.Append(CultureInfo.InvariantCulture, $"$l = $have[{AreaFile.Quote(tag)}]; if (-not $l) {{ $l = (New-WinUserLanguageList {AreaFile.Quote(tag)})[0] }}; ");
            if (layouts.Count > 0)
                script.Append("$l.InputMethodTips.Clear(); ").AppendJoin("", layouts.Select(t => $"$l.InputMethodTips.Add({AreaFile.Quote(t)}); "));
            script.Append("$new.Add($l); ");
        }

        return script.Append("Set-WinUserLanguageList -LanguageList $new -Force -WarningAction SilentlyContinue").ToString();
    }

    protected override void ProcessRecord()
    {
        Language = string.IsNullOrWhiteSpace(Language) ? null : Language.Trim();
        Layout = string.IsNullOrWhiteSpace(Layout) ? null : Layout.Trim();
        if (Operation == "List")
        {
            foreach (var (tag, layouts) in Current())
                WriteObject(new Hashtable { ["tag"] = tag, ["layouts"] = layouts.ToArray() });
            return;
        }

        List<(string Tag, List<string> Layouts)> wanted;
        if (Operation == "Restore")
        {
            wanted = [];
            foreach (var entry in Saved ?? [])
            {
                var layouts = Field(entry, "layouts") is { } value
                    ? LanguagePrimitives.ConvertTo<string[]>(value).Select(CheckSaved).ToList()
                    : [];
                wanted.Add((CheckLanguage(Field(entry, "tag")?.ToString()), layouts));
            }

            if (wanted.Count == 0)
                throw new InvalidOperationException("The saved language list is empty.");
        }
        else
        {
            if (Operation == "Add" && Layout is not null && !LayoutInstalled(CheckLayout(Layout)))
                throw new InvalidOperationException($"Windows doesn't have the keyboard layout {Layout[5..]}.");
            wanted = Plan(Current(), Operation, Language, Layout);
        }

        if (Check)
        {
            WriteObject(true);
            return;
        }

        RunScript(SetScript(wanted));
        WriteObject(string.Join("; ", wanted.Select(w => $"{w.Tag}: {string.Join(", ", w.Layouts)}")));
    }

    /// <summary>A saved entry's field, whether it came back as a hashtable or an object.</summary>
    internal static object? Field(object entry, string name)
    {
        var target = entry is PSObject ps ? ps.BaseObject : entry;
        if (target is IDictionary dictionary)
            return dictionary.Contains(name) ? Unwrap(dictionary[name]) : null;
        return Unwrap(PSObject.AsPSObject(entry).Properties[name]?.Value);

        static object? Unwrap(object? value) => value is PSObject inner ? inner.BaseObject : value;
    }
}
