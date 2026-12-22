using JumpBag.Engine;

namespace JumpBag.Core.Tests;

/// <summary>Engine options for tests: never create real restore points on the machine running the tests.</summary>
internal static class TestEngineOptions
{
    public static CheckResult FakeRestorePoint(string description) => new(false, "skipped: test run");

    public static EngineOptions Safe(EngineOptions? options = null) =>
        (options ?? new EngineOptions()) with { CreateRestorePoint = FakeRestorePoint };
}
