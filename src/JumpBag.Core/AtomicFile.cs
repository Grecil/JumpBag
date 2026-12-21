using System.Text;

namespace JumpBag.Core;

/// <summary>
/// Files several JumpBag processes share (the CLI, the MCP server, the session broker, the watcher service).
/// A save writes a temp file and swaps it in, so a crash never leaves half a file; a read opens the file so
/// that swap isn't blocked. A reader that opened it some other way (File.ReadAllText) only delays the swap.
/// </summary>
public static class AtomicFile
{
    private const int Retries = 10;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>Replaces the file's text. A null encoding means UTF-8 without a BOM, like File.WriteAllText.</summary>
    public static void Write(string path, string text, Encoding? encoding = null)
    {
        // Write to what a symbolic link (a dotfiles setup) points at, so the swap doesn't turn the link into a plain file.
        if (new FileInfo(path).LinkTarget is not null)
            path = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        var temp = $"{path}.{Guid.NewGuid():N}.tmp"; // a name for each save, so two processes saving one file never share a temp file
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using (var writer = new StreamWriter(stream, encoding ?? new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true))
                    writer.Write(text);
                stream.Flush(flushToDisk: true);
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    // Replace, not Move: MoveFileEx is refused while any reader has the file open, even one sharing delete.
                    if (File.Exists(path))
                        File.Replace(temp, path, destinationBackupFileName: null);
                    else
                        File.Move(temp, path);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < Retries)
                {
                    // Another process has the file open without sharing delete; it lets go in moments.
                    Thread.Sleep(RetryDelay);
                }
            }
        }
        finally
        {
            File.Delete(temp); // nothing is there after the swap; a failed save leaves no temp file behind
        }
    }

    /// <summary>All the file's text, detecting a BOM, opened so a writer's swap can still go through.</summary>
    public static string Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
