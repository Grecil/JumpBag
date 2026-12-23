using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace JumpBag.Core.Packs;

internal static partial class YamlLoader
{
    // Unknown keys are errors, so a typo such as "rolback" can't silently drop a rollback.
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .Build();

    private static readonly IDeserializer DuplicateKeyChecker = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .WithDuplicateKeyChecking()
        .Build();

    [GeneratedRegex(@"^\(Line: \d+, Col: \d+, Idx: \d+\) - \(Line: \d+, Col: \d+, Idx: \d+\): ")]
    private static partial Regex LocationPrefix();

    public static T? Load<T>(string path, List<ValidationIssue> issues)
        where T : class
    {
        try
        {
            var yaml = File.ReadAllText(path);
            var result = Deserializer.Deserialize<T>(yaml);
            if (result is null)
                issues.Add(new ValidationIssue(Severity.Error, "yaml.empty", path, "The file is empty."));
            else
                ReportDuplicateKey<T>(yaml, path, issues);
            return result;
        }
        catch (YamlException ex)
        {
            var message = ex.InnerException is { } inner && ex.Message.Contains("Exception during deserialization", StringComparison.Ordinal)
                ? inner.Message
                : LocationPrefix().Replace(ex.Message, "");
            issues.Add(new ValidationIssue(Severity.Error, "yaml.invalid", path, message, (int)ex.Start.Line));
            return null;
        }
    }

    /// <summary>A key written twice is reported, but the file still loads: the last one counts, as in earlier versions.</summary>
    private static void ReportDuplicateKey<T>(string yaml, string path, List<ValidationIssue> issues)
    {
        try
        {
            DuplicateKeyChecker.Deserialize<T>(yaml);
        }
        catch (YamlException ex)
        {
            issues.Add(new ValidationIssue(Severity.Error, PackValidator.DuplicateKeyCode, path,
                "A key is written twice here. Only the last one counts, so remove the other.", (int)ex.Start.Line));
        }
    }
}
