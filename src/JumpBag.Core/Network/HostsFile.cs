namespace JumpBag.Core.Network;

public sealed record HostsReport(int Entries, int Blocking, List<string> AffectsChecks);

/// <summary>Reads the hosts file, which overrides DNS for the names it lists. Read-only.</summary>
public static class HostsFile
{
    /// <summary>Names the diagnosis and Windows' own connectivity check depend on.</summary>
    private static readonly string[] CheckedNames =
        ["www.msftconnecttest.com", "msftconnecttest.com", "ipv6.msftconnecttest.com", "www.microsoft.com", "microsoft.com", "dns.msftncsi.com"];

    public static HostsReport Read()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");
        try
        {
            return Parse(File.ReadAllLines(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HostsReport(0, 0, []);
        }
    }

    internal static HostsReport Parse(IEnumerable<string> lines)
    {
        var entries = 0;
        var blocking = 0;
        var affects = new List<string>();
        foreach (var raw in lines)
        {
            var line = raw.Split('#', 2)[0].Trim();
            var parts = line.Split((char[])[' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                continue;

            var address = parts[0];
            foreach (var name in parts.Skip(1))
            {
                if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase))
                    continue;

                entries++;
                if (address is "0.0.0.0" or "127.0.0.1" or "::" or "::1")
                    blocking++;
                if (CheckedNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                    affects.Add($"{name} -> {address}");
            }
        }

        return new HostsReport(entries, blocking, affects);
    }
}
