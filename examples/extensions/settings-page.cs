// A page in the settings of the desktop app and in /settings of the terminal.
// Try: tausharp -e examples/extensions/settings-page.cs, then /settings and "Greeting".
using System.Text.Json;

public class SettingsPageExample : IExtension
{
    sealed record Config(bool On = true, string Language = "en", string Name = "");

    static string FileIn(string agentDir) => Path.Combine(agentDir, "greeting.json");
    static Config Load(string agentDir) => File.Exists(FileIn(agentDir)) ? JsonSerializer.Deserialize<Config>(File.ReadAllText(FileIn(agentDir))) ?? new() : new();
    static string Text(Config c) => $"{(c.Language == "de" ? "Hallo" : "Hello")}{(c.Name.Length > 0 ? " " + c.Name : "")}!";

    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterSettings(new()
        {
            Title = "Greeting",
            Description = "Says hello when a session starts.",
            Fields = ctx =>
            {
                // Runs again after each change, so the fields always show what is stored.
                var c = Load(ctx.AgentDir);
                // Replaces the file in one step, because a session can read it at the same time.
                Task Save(Config changed) { AtomicFile.WriteAllText(FileIn(ctx.AgentDir), JsonSerializer.Serialize(changed)); return Task.CompletedTask; }
                List<SettingsField> fields = [new ToggleField("on", "Say hello", null, c.On, (on, _) => Save(c with { On = on }))];
                if (c.On) fields.AddRange(
                [
                    new ChoiceField("language", "Language", null, c.Language, [new("en", "English"), new("de", "German")], (v, _) => Save(c with { Language = v })),
                    new TextField("name", "Your name", "Leave it empty for a greeting without a name.", c.Name, (v, _) =>
                        v.Length > 40 ? throw new ArgumentException("This name is too long.") : Save(c with { Name = v })),
                    new ButtonField("test", "Preview", null, "Show", _ => Task.FromResult<string?>(Text(Load(ctx.AgentDir)))),
                ]);
                return fields;
            },
        });
        // Read when it is needed, because the page can change it while sessions are open.
        tau.On<SessionStartEvent>((_, ctx) => { if (Load(ctx.AgentDir) is { On: true } c) ctx.UI.Notify(Text(c)); return Task.CompletedTask; });
        return Task.CompletedTask;
    }
}
