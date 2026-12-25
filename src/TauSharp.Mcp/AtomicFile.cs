namespace TauSharp.Mcp;

internal static class AtomicFile
{
    /// <summary>
    /// Replace a file in one step, so readers never see a partial one. Symbolic links are followed. The file keeps its
    /// permissions; <paramref name="secret"/> files are readable by the user alone.
    /// </summary>
    public static void Write(string path, string content, bool secret = false)
    {
        if (File.Exists(path)) path = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? path;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
            {
                if (secret) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                else if (File.Exists(path)) options.UnixCreateMode = File.GetUnixFileMode(path);
            }
            using (var writer = new StreamWriter(path: temp, options)) writer.Write(content);
            Replace(temp, path);
        }
        catch
        {
            File.Delete(temp);
            throw;
        }
    }

    private static void Replace(string from, string to)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(from, to, overwrite: true); return; }
            // On Windows a reader or a virus scanner that has the file open for a moment makes the replace fail.
            catch (Exception e) when (OperatingSystem.IsWindows() && attempt < 50 && e is (IOException or UnauthorizedAccessException)) { Thread.Sleep(20); }
        }
    }
}
