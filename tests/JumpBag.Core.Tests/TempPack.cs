namespace JumpBag.Core.Tests;

/// <summary>Builds a throwaway pack folder for one test and deletes it afterwards.</summary>
internal sealed class TempPack : IDisposable
{
    public const string PackYaml = """
        name: demo
        version: 0.1.0
        title: Demo pack
        maintainers: [tester]
        min_windows_build: 19045
        """;

    public const string ActionYaml = """
        id: demo.flag.set
        version: 1.0.0
        title: Set a flag
        tier: auto-undo
        elevation: none
        reboot: none
        touches: [registry]
        commands: [Set-ItemProperty]
        capture:
          - registry_value: { path: 'HKCU:\Software\Test', name: Flag }
        apply: flag.ps1#Apply
        verify:
          - registry_value_equals: { path: 'HKCU:\Software\Test', name: Flag, value: '1' }
        rollback: flag.ps1#Rollback
        """;

    public const string Script = """
        function Apply { Set-ItemProperty -Path 'HKCU:\Software\Test' -Name Flag -Value 1 }
        function Rollback { param($Captured) }
        """;

    public const string TestScript = "Describe 'demo.flag.set' { }";

    private readonly string root;

    public TempPack(string name = "demo")
    {
        root = Path.Combine(Path.GetTempPath(), "agent-tests", Guid.NewGuid().ToString("N"));
        Dir = Path.Combine(root, name);
        Directory.CreateDirectory(Dir);
    }

    public string Dir { get; }

    /// <summary>A pack with one valid action, its script and a test file.</summary>
    public static TempPack Valid() => new TempPack()
        .Write("pack.yaml", PackYaml)
        .Write("actions/flag.set.yaml", ActionYaml)
        .Write("actions/flag.ps1", Script)
        .Write("tests/flag.Tests.ps1", TestScript);

    public TempPack Write(string relativePath, string content)
    {
        var path = Path.Combine(Dir, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return this;
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
            // Leftover temp folders are harmless.
        }
    }
}
