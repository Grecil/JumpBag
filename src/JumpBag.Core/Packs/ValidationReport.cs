namespace JumpBag.Core.Packs;

public enum Severity
{
    Error,
    Warning,
}

public sealed record ValidationIssue(Severity Severity, string Code, string File, string Message, int? Line = null);

public sealed record ValidationReport(
    string PackDirectory,
    string? PackName,
    int ActionCount,
    IReadOnlyList<ValidationIssue> Issues)
{
    public bool HasErrors => Issues.Any(issue => issue.Severity == Severity.Error);
}
