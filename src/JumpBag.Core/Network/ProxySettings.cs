using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using JumpBag.Core.Insight;
using Microsoft.Win32;

namespace JumpBag.Core.Network;

/// <summary>The proxy settings in Settings, Network, Proxy (WinINet), which browsers and most apps follow.</summary>
public sealed record UserProxy(bool ManualProxy, string? Server, string? Bypass, bool SetupScript, string? SetupScriptUrl, bool AutoDetect)
{
    public bool Configured => ManualProxy || SetupScript;
}

public sealed record ProxyReport
{
    public UserProxy? User { get; init; }

    /// <summary>The machine-wide WinHTTP proxy (netsh winhttp), used by Windows Update and many services. Null when direct.</summary>
    public string? MachineProxy { get; init; }

    /// <summary>HTTP_PROXY and similar variables, which command-line and developer tools follow.</summary>
    public Dictionary<string, string> EnvironmentVariables { get; init; } = [];
}

/// <summary>Reads proxy settings. Credentials embedded in proxy addresses are masked.</summary>
public static partial class ProxySettings
{
    internal const string InternetSettings = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    public static ProxyReport Read() => new()
    {
        User = ReadUser(),
        MachineProxy = ReadMachine(),
        EnvironmentVariables = ReadEnvironment(),
    };

    private static UserProxy ReadUser()
    {
        // DefaultConnectionSettings is what Windows actually uses; the separate values mirror it.
        if (Reg.Get(RegistryHive.CurrentUser, $@"{InternetSettings}\Connections", "DefaultConnectionSettings") is byte[] blob
            && ParseConnectionSettings(blob) is { } parsed)
        {
            return new UserProxy(
                (parsed.Flags & ProxyFlag) != 0,
                Mask(parsed.Server),
                parsed.Bypass,
                (parsed.Flags & ScriptFlag) != 0,
                Mask(parsed.ScriptUrl),
                (parsed.Flags & AutoDetectFlag) != 0);
        }

        var server = Reg.Str(RegistryHive.CurrentUser, InternetSettings, "ProxyServer");
        var script = Reg.Str(RegistryHive.CurrentUser, InternetSettings, "AutoConfigURL");
        return new UserProxy(
            Reg.Int(RegistryHive.CurrentUser, InternetSettings, "ProxyEnable") == 1,
            Mask(server),
            Reg.Str(RegistryHive.CurrentUser, InternetSettings, "ProxyOverride"),
            !string.IsNullOrEmpty(script),
            Mask(script),
            AutoDetect: true);
    }

    private static string? ReadMachine()
    {
        if (Reg.Get(RegistryHive.LocalMachine, $@"{InternetSettings}\Connections", "WinHttpSettings") is not byte[] blob)
            return null;

        return ParseConnectionSettings(blob) is { } parsed && (parsed.Flags & ProxyFlag) != 0 && !string.IsNullOrEmpty(parsed.Server)
            ? Mask(parsed.Server)
            : null;
    }

    private static Dictionary<string, string> ReadEnvironment()
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" })
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                result[name] = Mask(value)!;
        }

        return result;
    }

    internal const int DirectFlag = 0x01;
    internal const int ProxyFlag = 0x02;
    internal const int ScriptFlag = 0x04;
    internal const int AutoDetectFlag = 0x08;

    internal sealed record ConnectionSettings(int Flags, string? Server, string? Bypass, string? ScriptUrl);

    /// <summary>
    /// Parses the binary connection settings: a version, a change counter, flags, then the proxy server,
    /// the bypass list and the setup script address, each as a length followed by ANSI text.
    /// WinHTTP's machine-wide setting uses the same layout up to the bypass list.
    /// </summary>
    internal static ConnectionSettings? ParseConnectionSettings(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 12)
            return null;

        var flags = BinaryPrimitives.ReadInt32LittleEndian(blob[8..]);
        var offset = 12;
        var server = ReadString(blob, ref offset);
        var bypass = ReadString(blob, ref offset);
        var script = ReadString(blob, ref offset);
        return new ConnectionSettings(flags, server, bypass, script);
    }

    private static string? ReadString(ReadOnlySpan<byte> blob, ref int offset)
    {
        if (offset + 4 > blob.Length)
            return null;

        var length = BinaryPrimitives.ReadInt32LittleEndian(blob[offset..]);
        offset += 4;
        if (length <= 0 || offset + length > blob.Length)
            return null;

        var text = Encoding.Latin1.GetString(blob.Slice(offset, length)).TrimEnd('\0');
        offset += length;
        return text.Length == 0 ? null : text;
    }

    /// <summary>Masks a user name and password in an address such as http://user:pass@proxy:8080.</summary>
    internal static string? Mask(string? address) =>
        address is null ? null : Credentials().Replace(address, "${scheme}<credentials>@");

    [GeneratedRegex(@"(?<scheme>^|//|=|;)[^/@;=\s]+@")]
    private static partial Regex Credentials();
}
