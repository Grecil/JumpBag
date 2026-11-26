using System.Collections;
using System.Globalization;
using System.Management.Automation;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace JumpBag.Engine;

/// <summary>
/// Edit-KeyboardLayout: adds or removes one keyboard layout in the user's language list, or puts a saved
/// list back. Windows' International module does the writing (Set-WinUserLanguageList), but its list
/// objects can't be changed from ConstrainedLanguage, so this cmdlet edits them. The order of languages
/// is never changed (the first is the preferred display language), and the last keyboard of the first
/// language, or the last keyboard overall, is never removed.
/// </summary>
[Cmdlet(VerbsData.Edit, "KeyboardLayout")]
[OutputType(typeof(string))]
public sealed partial class KeyboardLayoutCommand : PSCmdlet
{
    [Parameter(Mandatory = true)]
    [ValidateSet("Add", "Remove", "Restore")]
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

    /// <summary>Plans a change on a plain copy of the list: (tag, keyboards) in order. Throws when the change isn't allowed.</summary>
    internal static List<(string Tag, List<string> Layouts)> Plan(List<(string Tag, List<string> Layouts)> current, string operation, string? language, string? layout)
    {
        var list = current.Select(l => (l.Tag, Layouts: l.Layouts.ToList())).ToList();
        int Find(string tag) => list.FindIndex(l => l.Tag.Equals(tag, StringComparison.OrdinalIgnoreCase));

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

    private IList Invoke(string script, params object[] args)
    {
        var output = InvokeCommand.InvokeScript(script, true, System.Management.Automation.Runspaces.PipelineResultTypes.None, null, args);
        var items = new List<object>();
        foreach (var item in output)
        {
            if (item?.BaseObject is IList inner)
                items.AddRange(inner.Cast<object>());
            else if (item?.BaseObject is { } single)
                items.Add(single);
        }

        return items;
    }

    private static string Tag(object language) => (string)PSObject.AsPSObject(language).Properties["LanguageTag"].Value;

    private static IList Tips(object language) => (IList)PSObject.AsPSObject(language).Properties["InputMethodTips"].Value;

    private object NewLanguage(string tag) =>
        Invoke("param($t) New-WinUserLanguageList -Language $t", tag).Cast<object>().FirstOrDefault()
        ?? throw new InvalidOperationException($"Windows couldn't add the language {tag}.");

    protected override void ProcessRecord()
    {
        Language = string.IsNullOrWhiteSpace(Language) ? null : Language.Trim();
        Layout = string.IsNullOrWhiteSpace(Layout) ? null : Layout.Trim();
        var languages = Invoke("Get-WinUserLanguageList").Cast<object>().ToList();
        var current = languages.Select(l => (Tag(l), Tips(l).Cast<string>().ToList())).ToList();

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
            wanted = Plan(current, Operation, Language, Layout);
        }

        if (Check)
        {
            WriteObject(true);
            return;
        }

        // Rebuild the list in the wanted order, keeping each existing language's own settings.
        var chosen = wanted.Select(w => languages.FirstOrDefault(l => Tag(l).Equals(w.Tag, StringComparison.OrdinalIgnoreCase)) ?? NewLanguage(w.Tag)).ToList();
        var result = NewContainer(chosen[0]);
        foreach (var ((_, layouts), language) in wanted.Zip(chosen))
        {
            if (layouts.Count > 0)
            {
                var tips = Tips(language);
                tips.Clear();
                foreach (var layout in layouts)
                    tips.Add(layout);
            }

            result.Add(language);
        }

        Invoke("param($l) Set-WinUserLanguageList -LanguageList $l -Force -WarningAction SilentlyContinue", result);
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

    /// <summary>An empty list of the type Set-WinUserLanguageList takes (a list of the language objects' own type).</summary>
    private static IList NewContainer(object language) =>
        (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(language.GetType()))!;
}
