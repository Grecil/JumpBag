namespace JumpBag.Core.Setup;

/// <summary>
/// Programs started from a packaged (Store) app, such as the Claude desktop app's terminal, see a private copy
/// of AppData: a folder they create there exists only for that app, so an install made from inside it would be
/// invisible to a normal terminal and to the other clients.
/// </summary>
public static class PackagedApp
{
    /// <summary>The private copy of %LOCALAPPDATA% this process writes to, or null when its writes are real.</summary>
    public static string? PrivateLocalAppData()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var probe = "jumpbag-setup-probe-" + Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(local, probe);
        try
        {
            Directory.CreateDirectory(path);
            foreach (var package in Directory.EnumerateDirectories(Path.Combine(local, "Packages")))
            {
                var redirected = Path.Combine(package, "LocalCache", "Local");
                if (Directory.Exists(Path.Combine(redirected, probe)))
                    return redirected;
            }

            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            try
            {
                Directory.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
