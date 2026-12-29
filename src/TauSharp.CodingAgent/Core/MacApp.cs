using System.Diagnostics;
using System.Text.RegularExpressions;

namespace TauSharp.CodingAgent;

/// <summary>
/// TauSharp.app on a Mac. Its signature covers every file in it, so an update replaces the whole app, and nothing is ever written
/// into it. The download waits in a hidden folder next to the app, because only a move on the same disk happens at once.
/// </summary>
public sealed partial class MacApp(string folder) : Installation(folder)
{
    const string Identifier = "com.berezhnyk.tausharp.desktop";
    /// <summary>Where the app has .NET, the libraries and the programs for the terminal.</summary>
    const string Programs = "Contents/Resources/tausharp";

    /// <summary>The app that a folder of programs belongs to, or null when that is an unpacked archive or a build from source.</summary>
    internal static string? Containing(string programs)
    {
        programs = Path.TrimEndingDirectorySeparator(programs);
        return programs.EndsWith("/" + Programs, StringComparison.Ordinal) && programs[..^(Programs.Length + 1)] is var app && IsApp(app) ? app : null;
    }

    internal static bool IsApp(string folder) => folder.TrimEnd('/').EndsWith(".app", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(folder, "Contents/Info.plist"));

    /// <summary>Has only <c>tau</c> and <c>tausharp</c>, for <c>PATH</c>.</summary>
    public string CommandFolder => Path.Combine(Folder, "Contents/Resources/bin");

    /// <summary>False while the app runs from the disk image, or from the random folder where macOS puts an app that was never moved after its download.</summary>
    public bool IsInstalled => !Folder.StartsWith("/Volumes/", StringComparison.Ordinal) && !Folder.Contains("/AppTranslocation/", StringComparison.Ordinal);

    protected override string Work => Path.Combine(Path.GetDirectoryName(Folder)!, $".{Path.GetFileNameWithoutExtension(Folder)}.update");
    protected override string NotWritable => IsInstalled
        ? $"TauSharp may not change {Path.GetDirectoryName(Folder)}. Move the app to a folder that you may write to, such as Applications in your home folder."
        : "Move TauSharp to your Applications folder and open it from there. Then it can update itself.";
    protected override string Program(string folder, string name) => Path.Combine(folder, Programs, name);
    protected override bool Holds(string program) => AppPaths.IsInside(program, Folder);
    // Through the system and not as a child of this process, so that it is an app of its own in the dock.
    protected override void OpenApp() => Process.Start(new ProcessStartInfo("/usr/bin/open", ["-n", Folder]) { WorkingDirectory = "/" })?.Dispose();

    protected override async Task<string?> UnpackAsync(string file, string name, CancellationToken ct)
    {
        var image = Path.Combine(Work, "image");
        Directory.CreateDirectory(image);
        // Left over when an earlier update was interrupted.
        await RunAsync("/usr/bin/hdiutil", ["detach", image, "-force", "-quiet"], ct);
        if (await RunAsync("/usr/bin/hdiutil", ["attach", file, "-readonly", "-nobrowse", "-noautoopen", "-mountpoint", image], ct) is { Code: not 0 } failed) throw new UpdateException($"The download could not be opened: {failed.Output}");
        try
        {
            if (Directory.GetDirectories(image, "*.app").FirstOrDefault() is not { } inside) return null;
            var app = Path.Combine(New, Path.GetFileName(inside));
            await CopyAsync(inside, app, ct);
            await CheckSignatureAsync(app, ct);
            return app;
        }
        finally { await RunAsync("/usr/bin/hdiutil", ["detach", image, "-force", "-quiet"], CancellationToken.None); }
    }

    /// <summary>The new app must be intact and come from the team that signed this one.</summary>
    internal async Task CheckSignatureAsync(string app, CancellationToken ct = default)
    {
        var team = TeamLine().Match((await RunAsync("/usr/bin/codesign", ["-d", "--verbose=2", Folder], ct)).Output) is { Success: true } m ? m.Groups[1].Value : null;
        List<string> check = ["--verify", "--deep", "--strict"];
        // A test build has no team. For it, the checksum of the download has to do. The two fields stand for a Developer ID certificate.
        if (team is not null) check.AddRange(["-R", $"=identifier \"{Identifier}\" and anchor apple generic and certificate 1[field.1.2.840.113635.100.6.2.6] exists and certificate leaf[field.1.2.840.113635.100.6.1.13] exists and certificate leaf[subject.OU] = \"{team}\""]);
        if (await RunAsync("/usr/bin/codesign", [.. check, app], ct) is { Code: not 0 } failed)
            throw new UpdateException($"The update is not signed by the developer of this app, so it was not installed: {failed.Output}");
    }

    [GeneratedRegex("^TeamIdentifier=([A-Z0-9]{10})$", RegexOptions.Multiline)] private static partial Regex TeamLine();

    /// <summary>Exchanges the app for the one that has <paramref name="unpacked"/> as its folder of programs.</summary>
    internal override async Task SwapAsync(string unpacked)
    {
        var source = Containing(unpacked) ?? throw new UpdateException("The unpacked update is incomplete.");
        if (Directory.Exists(Old)) Directory.Delete(Old, true);
        Directory.CreateDirectory(Old);
        // A copy, because this program still loads files from the unpacked one.
        var (next, before) = (Path.Combine(Work, "next.app"), Path.Combine(Old, Path.GetFileName(Folder)));
        if (Directory.Exists(next)) Directory.Delete(next, true);
        await CopyAsync(source, next, CancellationToken.None);
        Directory.Move(Folder, before);
        try { Directory.Move(next, Folder); }
        catch { Directory.Move(before, Folder); throw; }
    }

    private static async Task CopyAsync(string from, string to, CancellationToken ct)
    {
        if (await RunAsync("/usr/bin/ditto", [from, to], ct) is { Code: not 0 } failed) throw new IOException(failed.Output);
    }

    private static async Task<(int Code, string Output)> RunAsync(string program, IEnumerable<string> args, CancellationToken ct)
    {
        using var p = Process.Start(new ProcessStartInfo(program, args) { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = "/" })!;
        try
        {
            var (output, errors) = (p.StandardOutput.ReadToEndAsync(ct), p.StandardError.ReadToEndAsync(ct));
            var text = await output + await errors;
            await p.WaitForExitAsync(ct);
            return (p.ExitCode, text.Trim());
        }
        catch (OperationCanceledException) { p.Kill(); throw; }
    }
}
