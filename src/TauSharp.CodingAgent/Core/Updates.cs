using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using TauSharp.Ai;

namespace TauSharp.CodingAgent;

/// <param name="Notes">What changed, as markdown.</param>
/// <param name="Archive">The download for this system. Null when the release has none.</param>
public sealed record Release(string Version, string Url, string Notes, ReleaseArchive? Archive);
public sealed record ReleaseArchive(string Name, string Url, long Size, string Sha256);

/// <summary>An update that could not be installed, in words for the user.</summary>
public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Looks for newer versions on GitHub.</summary>
public static class Updates
{
    public const string Repository = "Berezhnyk/TauSharp";
    /// <summary>
    /// GitHub's list of releases, or a copy of it at <c>TAUSHARP_UPDATE_URL</c>. Without previews it is only the latest release,
    /// because a preview comes out almost every night and enough of them would push that release out of the list.
    /// </summary>
    public static string Feed(bool previews) => AppPaths.Env("UPDATE_URL") ?? $"https://api.github.com/repos/{Repository}/releases{(previews ? "?per_page=30" : "/latest")}";
    /// <summary>False when the user turned the check at the start off.</summary>
    public static bool Automatic(Func<string, JsonNode?> setting) => !AppPaths.Offline && !AppPaths.EnvFlag("SKIP_VERSION_CHECK") && setting("updates.check").Bool() != false;

    /// <summary>Whether previews are offered. Until the user chooses, those who run one get the next one too.</summary>
    public static bool Previews(Func<string, JsonNode?> setting, string version) => setting("updates.previews").Bool() ?? SemVer.Parse(version).IsPrerelease;

    /// <summary>The system in the name of a release archive. The variant that runs now stays, also when the machine could run another.</summary>
    public static string Platform => (OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux") + "-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();

    /// <summary>The newest release after <paramref name="version"/>, or null.</summary>
    /// <param name="previews">Also offers pre-releases, as <see cref="Previews"/> says.</param>
    /// <param name="reinstall">Also returns <paramref name="version"/> itself when nothing newer is there.</param>
    public static async Task<Release?> CheckAsync(string version, bool previews, string? feed = null, bool reinstall = false, CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        using var r = new HttpRequestMessage(HttpMethod.Get, feed ?? Feed(previews));
        r.Headers.TryAddWithoutValidation("User-Agent", AppPaths.AppName); r.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        string text;
        try
        {
            using var a = await ProviderHttp.Client().SendAsync(r, limit.Token);
            a.EnsureSuccessStatusCode();
            text = await a.Content.ReadAsStringAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new HttpRequestException("GitHub did not answer in time."); }
        var mine = SemVer.Parse(version);
        var answer = JsonNode.Parse(text);
        return (answer as JsonArray ?? (IEnumerable<JsonNode?>)[answer])
            .Where(o => o.Get("draft").Bool() != true)
            .Select(o => (Release: o, Version: SemVer.TryParse(o.Get("tag_name").Str() ?? "", out var v) ? v : default))
            .Where(o => o.Version.CompareTo(mine) is var newer && (newer > 0 || reinstall && newer == 0) && (previews || !o.Version.IsPrerelease && o.Release.Get("prerelease").Bool() != true))
            .OrderByDescending(o => o.Version)
            .Select(o => new Release(o.Version.ToString(), o.Release.Get("html_url").Str() ?? $"https://github.com/{Repository}/releases", o.Release.Get("body").Str() ?? "", Archive(o.Release!, o.Version.ToString())))
            .FirstOrDefault();
    }

    private static ReleaseArchive? Archive(JsonNode release, string version)
    {
        var name = $"tausharp-{version}-{Platform}{(Installation.Current is MacApp ? ".dmg" : OperatingSystem.IsWindows() ? ".zip" : ".tar.gz")}";
        // Without a checksum there is no way to tell a damaged download, so it does not count.
        return (release.Get("assets") as JsonArray)?.FirstOrDefault(a => a.Get("name").Str() == name) is { } asset
            && asset.Get("browser_download_url").Str() is { } url && asset.Get("digest").Str() is { } digest && digest.StartsWith("sha256:")
            ? new(name, url, asset.Get("size").Long(), digest[7..]) : null;
    }
}

/// <summary>
/// The folder of an unpacked release archive, which can replace itself with a newer one.
/// The new version is unpacked in <c>.update</c> inside the folder, and its own <c>tausharp</c> then swaps the files, because a
/// program should not replace the files it still loads from. The earlier files come back when something fails.
/// </summary>
public class Installation(string folder)
{
    /// <summary>Names every file of the archive. Only an unpacked archive has it: a build from source or a package of another tool does not.</summary>
    public const string ListFile = "tausharp.files";
    /// <summary>First argument that makes <c>tausharp</c> swap files. Earlier versions start later ones with it, so it must keep its meaning.</summary>
    public const string ApplyArgument = "--apply-update";

    public string Folder { get; } = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    protected virtual string Work => Path.Combine(Folder, ".update");
    protected string New => Path.Combine(Work, "new");
    protected string Old => Path.Combine(Work, "old");
    private string ResultFile => Path.Combine(Work, "result.txt");

    /// <summary>The installation this program runs from, or null when it cannot update itself.</summary>
    public static Installation? Current { get; } = MacApp.Containing(AppContext.BaseDirectory) is { } app ? new MacApp(app)
        : File.Exists(Path.Combine(AppContext.BaseDirectory, ListFile)) ? new Installation(AppContext.BaseDirectory) : null;

    internal static Installation At(string folder) => MacApp.IsApp(folder) ? new MacApp(folder) : new Installation(folder);

    /// <summary>Whether a running program belongs to this installation.</summary>
    protected virtual bool Holds(string program) => string.Equals(Path.GetDirectoryName(program), Folder, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    /// <summary>Another TauSharp that runs from this folder. It would load a mix of old and new files.</summary>
    public bool IsUsedByOthers(params int[] except)
    {
        foreach (var name in new[] { "tausharp", "tau", "tausharp-desktop" })
            foreach (var p in Process.GetProcessesByName(name))
                using (p)
                    try
                    {
                        if (p.Id != Environment.ProcessId && !except.Contains(p.Id) && p.MainModule?.FileName is { } file && Holds(Path.GetFullPath(file))) return true;
                    }
                    catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { /* It belongs to another user, or it ended. */ }
        return false;
    }

    // ---- Download ----

    protected virtual string NotWritable => $"TauSharp may not change its own folder, {Folder}.";

    /// <summary>Downloads and unpacks a release and checks that it starts. Nothing is replaced yet.</summary>
    public async Task<string> PrepareAsync(Release release, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        var archive = release.Archive ?? throw new UpdateException($"TauSharp {release.Version} has no download for {Updates.Platform}.");
        // It would delete the new download together with what the last update left behind.
        await _cleanup.WaitAsync(ct);
        try
        {
            Directory.CreateDirectory(Work);
            if (OperatingSystem.IsWindows()) File.SetAttributes(Work, FileAttributes.Hidden | FileAttributes.Directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new UpdateException(NotWritable, e); }
        FileStream one;
        try { one = new(Path.Combine(Work, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException e) { throw new UpdateException("Another TauSharp window is updating already.", e); }
        using (one)
            try
            {
                var file = Path.Combine(Work, "download");
                await DownloadAsync(archive, file, progress, ct);
                if (Directory.Exists(New)) Directory.Delete(New, true);
                Directory.CreateDirectory(New);
                var unpacked = await UnpackAsync(file, archive.Name, ct) ?? throw new UpdateException("The downloaded archive is not a TauSharp release.");
                File.Delete(file);
                await TryStartAsync(unpacked, ct);
                return unpacked;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException) { throw new UpdateException($"The update could not be downloaded: {e.Message}", e); }
    }

    /// <summary>Unpacks the download into <see cref="New"/>. Returns the new version there, or null when it is something else.</summary>
    protected virtual async Task<string?> UnpackAsync(string file, string name, CancellationToken ct)
    {
        await using (var data = File.OpenRead(file))
            if (name.EndsWith(".zip")) await ZipFile.ExtractToDirectoryAsync(data, New, ct);
            else await using (var tar = new GZipStream(data, CompressionMode.Decompress)) await TarFile.ExtractToDirectoryAsync(tar, New, false, ct);
        return Directory.GetDirectories(New).FirstOrDefault(d => File.Exists(Path.Combine(d, ListFile)));
    }

    private static async Task DownloadAsync(ReleaseArchive archive, string file, IProgress<double>? progress, CancellationToken ct)
    {
        using var stalled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            stalled.CancelAfter(TimeSpan.FromMinutes(1));
            using var r = new HttpRequestMessage(HttpMethod.Get, archive.Url);
            r.Headers.TryAddWithoutValidation("User-Agent", AppPaths.AppName);
            using var a = await ProviderHttp.Client().SendAsync(r, HttpCompletionOption.ResponseHeadersRead, stalled.Token);
            a.EnsureSuccessStatusCode();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var from = await a.Content.ReadAsStreamAsync(stalled.Token))
            await using (var to = File.Create(file))
            {
                var buffer = new byte[1 << 17]; long done = 0; var shown = 0;
                for (int n; (n = await from.ReadAsync(buffer, stalled.Token)) > 0;)
                {
                    stalled.CancelAfter(TimeSpan.FromMinutes(1));
                    hash.AppendData(buffer, 0, n);
                    await to.WriteAsync(buffer.AsMemory(0, n), stalled.Token);
                    done += n;
                    if (archive.Size > 0 && (int)(100 * done / archive.Size) is var percent && percent > shown) progress?.Report((shown = percent) / 100.0);
                }
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(archive.Sha256, StringComparison.OrdinalIgnoreCase)) throw new UpdateException("The download is damaged. Try again.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new HttpRequestException("the connection stalled."); }
    }

    /// <summary>Finds a version that cannot run here, for example because the system is too old, before it replaces one that can.</summary>
    private async Task TryStartAsync(string unpacked, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Program(unpacked, "tausharp"), "--version") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, WorkingDirectory = unpacked })!;
            try { await p.StandardOutput.ReadToEndAsync(limit.Token); await p.WaitForExitAsync(limit.Token); }
            catch (OperationCanceledException) { p.Kill(); throw; }
            if (p.ExitCode != 0) throw new UpdateException("The new version does not start on this computer, so the installed one stays.");
        }
        catch (System.ComponentModel.Win32Exception e) { throw new UpdateException($"The new version does not start on this computer, so the installed one stays: {e.Message}", e); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new UpdateException("The new version does not start on this computer, so the installed one stays."); }
    }

    /// <summary>Where a version in <paramref name="folder"/> has its programs.</summary>
    protected virtual string Program(string folder, string name) => Path.Combine(folder, OperatingSystem.IsWindows() ? name + ".exe" : name);

    // ---- Swap ----

    /// <summary>Starts the unpacked version, which replaces the files.</summary>
    /// <param name="restart">True: it waits until this process has ended, and then opens the desktop app. False: it replaces the files right away, and the caller ends soon after.</param>
    public Process Apply(string unpacked, bool restart) => Process.Start(new ProcessStartInfo(Program(unpacked, "tausharp"), [ApplyArgument, Folder, Environment.ProcessId.ToString(), restart ? "restart" : "return"])
        { UseShellExecute = false, CreateNoWindow = restart, WorkingDirectory = Folder }) ?? throw new UpdateException("The update could not be started.");

    /// <summary>Runs in the unpacked version. The arguments are those that <see cref="Apply"/> of an earlier version passed.</summary>
    public static async Task<int> RunApplyAsync(string[] args)
    {
        if (args is not [ApplyArgument, var folder, var id, var then] || !int.TryParse(id, out var caller)) return 2;
        var target = At(folder);
        var restart = then == "restart";
        string? error = null;
        try
        {
            if (restart) await WaitForEndAsync(caller);
            if (target.IsUsedByOthers(caller)) throw new UpdateException("TauSharp still runs in another window or terminal. Close it and update again.");
            await target.SwapAsync(AppContext.BaseDirectory);
            target.ShowVersion(AppPaths.Version);
        }
        // It is still open, so there is nothing to start again.
        catch (TimeoutException) { (error, restart) = ("TauSharp did not close, so it was not updated.", false); }
        catch (Exception e) { if (AppPaths.EnvFlag("DEBUG")) Console.Error.WriteLine(e); error = e is UpdateException ? e.Message : $"The update could not be installed, so the earlier version stays: {e.Message}"; }
        if (error is not null) Console.Error.WriteLine(error);
        try { Directory.CreateDirectory(target.Work); File.WriteAllText(target.ResultFile, error ?? ""); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Only the message is lost. */ }
        if (restart) target.OpenApp();
        return error is null ? 0 : 1;
    }

    protected virtual void OpenApp() => Process.Start(new ProcessStartInfo(Program(Folder, "tausharp-desktop")) { UseShellExecute = false, WorkingDirectory = AppPaths.Home })?.Dispose();

    /// <summary>Puts the new version into the list of installed apps of Windows, if the Windows installer (eng/windows/tausharp.iss) made this folder.</summary>
    private void ShowVersion(string version)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\{C52E9DAC-6635-4B67-AD6C-CF331CA762A8}_is1", true);
            if (key?.GetValue("InstallLocation") is string { Length: > 0 } place && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(place)), Folder, StringComparison.OrdinalIgnoreCase)) key.SetValue("DisplayVersion", version);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { /* The update itself has worked. */ }
    }

    private static async Task WaitForEndAsync(int id)
    {
        try
        {
            using var p = Process.GetProcessById(id);
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            await p.WaitForExitAsync(limit.Token);
        }
        catch (ArgumentException) { /* Ended already. */ }
        catch (OperationCanceledException) { throw new TimeoutException(); }
    }

    internal static IReadOnlyList<string> Files(string folder)
    {
        // Windows can start a program under a short name such as C:\Users\RUNNER~1, which has to compare equal to the long one.
        folder = Path.GetFullPath(folder);
        var list = Path.Combine(folder, ListFile);
        if (!File.Exists(list)) return [];
        var files = File.ReadAllLines(list).Where(l => l.Length > 0).Append(ListFile).Distinct().ToList();
        return files.Find(f => !AppPaths.IsInside(Path.GetFullPath(f, folder), folder)) is { } outside ? throw new UpdateException($"Unexpected file in the update: {outside}") : files;
    }

    /// <summary>Replaces the files of the installed version. Files that belong to neither version stay.</summary>
    internal virtual async Task SwapAsync(string unpacked)
    {
        unpacked = Path.TrimEndingDirectorySeparator(unpacked);
        var next = Files(unpacked);
        if (next.Count == 0) throw new UpdateException("The unpacked update is incomplete.");
        if (Directory.Exists(Old)) Directory.Delete(Old, true);
        List<string> moved = [], added = [];
        try
        {
            foreach (var f in Files(Folder).Union(next).Where(f => File.Exists(Path.Combine(Folder, f)))) { await MoveAsync(Path.Combine(Folder, f), Path.Combine(Old, f)); moved.Add(f); }
            // Copied and not moved, because this program runs from there.
            foreach (var f in next)
            {
                var to = Path.Combine(Folder, f);
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                added.Add(f);
                await RetryAsync(() => File.Copy(Path.Combine(unpacked, f), to, true));
            }
        }
        catch
        {
            // One file that resists must not keep the others from coming back.
            var lost = new List<string>();
            async Task Try(string f, Func<Task> restore) { try { await restore(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { lost.Add(f); } }
            foreach (var f in added.Except(moved)) await Try(f, () => RetryAsync(() => File.Delete(Path.Combine(Folder, f))));
            foreach (var f in moved) await Try(f, () => MoveAsync(Path.Combine(Old, f), Path.Combine(Folder, f)));
            if (lost.Count > 0) throw new UpdateException($"The update could not be installed, and these files did not come back: {string.Join(", ", lost.Take(5))}{(lost.Count > 5 ? " and others" : "")}. Download TauSharp again from https://github.com/{Updates.Repository}/releases.");
            throw;
        }
    }

    private static Task MoveAsync(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        return RetryAsync(() => File.Move(from, to, true));
    }

    /// <summary>A virus scanner can hold a file for a moment.</summary>
    private static async Task RetryAsync(Action change)
    {
        for (var i = 0; ; i++)
            try { change(); return; }
            catch (Exception e) when (i < 20 && e is (IOException and not FileNotFoundException and not DirectoryNotFoundException) or UnauthorizedAccessException) { await Task.Delay(250); }
    }

    private Task _cleanup = Task.CompletedTask;

    /// <summary>Call at the start: tells how the last update ended and removes what it left behind.</summary>
    /// <returns>Why the update failed, or null.</returns>
    public string? TakeResult()
    {
        if (!File.Exists(ResultFile)) return null;
        string error;
        try { error = File.ReadAllText(ResultFile); } catch (IOException) { return null; }
        _cleanup = Task.Run(async () =>
        {
            // The program that swapped the files may still be closing. What is left waits for the next start.
            for (var i = 0; i < 20; i++)
                try
                {
                    foreach (var d in new[] { New, Old }) if (Directory.Exists(d)) Directory.Delete(d, true);
                    Directory.Delete(Work, true);
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { await Task.Delay(500); }
        });
        return error.Length > 0 ? error : null;
    }
}
