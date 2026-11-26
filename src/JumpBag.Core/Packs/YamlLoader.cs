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

    [GeneratedRegex(@"^\(Line: \d+, Col: \d+, Idx: \d+\) - \(Line: \d+, Col: \d+, Idx: \d+\): ")]
    private static partial Regex LocationPrefix();

    public static T? Load<T>(string path, List<ValidationIssue> issues)
        where T : class
    {
        try
        {
            using var reader = File.OpenText(path);
            var result = Deserializer.Deserialize<T>(reader);
            if (result is null)
                issues.Add(new ValidationIssue(Severity.Error, "yaml.empty", path, "The file is empty."));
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
}
