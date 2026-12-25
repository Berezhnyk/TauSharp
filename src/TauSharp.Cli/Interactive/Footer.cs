using TauSharp.CodingAgent;
using TauSharp.Tui;

namespace TauSharp.Cli.Interactive;

sealed partial class InteractiveApp
{
    /// <summary>Directory, usage, context and model.</summary>
    sealed class Footer(InteractiveApp app) : IComponent
    {
        (string Left, double? Percent, string Context)? _stats;
        string? _branch; long _branchAt = -10_000;
        public void Changed() => _stats = null;
        public void Invalidate() => _stats = null;

        string? Branch()
        {
            if (Environment.TickCount64 - _branchAt < 3000) return _branch;
            _branchAt = Environment.TickCount64;
            try
            {
                for (var d = new DirectoryInfo(app.Session.Cwd); d is not null; d = d.Parent)
                {
                    var git = Path.Combine(d.FullName, ".git");
                    // Worktrees and submodules have a file that names the real directory.
                    if (File.Exists(git)) git = Path.GetFullPath(File.ReadAllText(git).Split("gitdir:")[^1].Trim(), d.FullName);
                    var head = Path.Combine(git, "HEAD");
                    if (!File.Exists(head)) continue;
                    var text = File.ReadAllText(head).Trim();
                    return _branch = text.StartsWith("ref: refs/heads/") ? text[16..] : "detached";
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { }
            return _branch = null;
        }

        (string, double?, string) Read()
        {
            var s = app.Session; var u = s.TotalUsage; var parts = new List<string>();
            if (u.Input > 0) parts.Add("↑" + Look.Tokens(u.Input));
            if (u.Output > 0) parts.Add("↓" + Look.Tokens(u.Output));
            if (u.CacheRead > 0) parts.Add("R" + Look.Tokens(u.CacheRead));
            if (u.CacheWrite > 0) parts.Add("W" + Look.Tokens(u.CacheWrite));
            if (u.CacheRead + u.CacheWrite > 0 && s.Store.Branch().Select(e => e.Message).OfType<Ai.AssistantMessage>().LastOrDefault()?.Usage is { } last && last.Input + last.CacheRead + last.CacheWrite is > 0 and var all) parts.Add($"CH{100.0 * last.CacheRead / all:0.0}%");
            var subscription = s.Model is { } m && s.Services.Models.GetOAuth(m.Provider) is { IsSubscription: true } && s.Services.Models.AuthSource(m.Provider) is "OAuth" or "oauth";
            if (u.Cost.Total > 0 || subscription) parts.Add($"${u.Cost.Total:0.000}" + (subscription ? " (sub)" : ""));
            var c = s.GetContextUsage(); var window = c?.ContextWindow ?? s.Model?.ContextWindow ?? 0;
            var context = (c is { Percent: null } ? "?" : $"{c?.Percent ?? 0:0.0}%") + "/" + Look.Tokens(window) + (s.Settings.Compaction(s.Model).Enabled ? " (auto)" : "");
            return (string.Join(' ', parts), c?.Percent, context);
        }

        public IReadOnlyList<string> Render(int width)
        {
            var s = app.Session; var look = app._look;
            var place = AppPaths.Display(s.Cwd) + (Branch() is { } b ? $" ({b})" : "") + (s.Name is { } n ? $" • {n}" : "");
            var (left, percent, context) = _stats ??= Read();
            var stats = (left.Length > 0 ? look.Dim(left + " ") : "") + look.Fg(percent > 90 ? "error" : percent > 70 ? "warning" : "dim", context);
            var model = s.Model is not { } m ? "no model" : m.Id + (m.Reasoning ? " • " + (s.ThinkingLevel == Ai.ThinkingLevel.Off ? "thinking off" : Ai.ThinkingLevels.Wire(s.ThinkingLevel)) : "") + (s.RoutedModel is { } r && m.Api == AgentSession.VirtualApi ? " → " + r.Id : "");
            var room = width - AnsiText.VisibleWidth(stats) - 2;
            if (s.Model is { } p && AnsiText.VisibleWidth($"({p.Provider}) {model}") <= room) model = $"({p.Provider}) {model}";
            model = room > 0 ? AnsiText.Truncate(model, room, "") : "";
            var lines = new List<string>
            {
                AnsiText.Truncate(look.Dim(place), width, "..."),
                AnsiText.Truncate(stats + new string(' ', Math.Max(0, width - AnsiText.VisibleWidth(stats) - AnsiText.VisibleWidth(model))) + look.Dim(model), width, ""),
            };
            if (app._statuses.Count > 0) lines.Add(AnsiText.Truncate(string.Join(' ', app._statuses.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Value.ReplaceLineEndings(" "))), width, "..."));
            return lines;
        }
    }
}
