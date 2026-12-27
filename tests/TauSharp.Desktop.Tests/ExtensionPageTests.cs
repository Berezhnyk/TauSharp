using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Tests;

/// <summary>Pages that extensions add to the settings, with a real extension in the user's folder.</summary>
public sealed class ExtensionPageTests
{
    private const string Source = """
        using System.Text.Json;
        public class Weather : IExtension
        {
            sealed record Config(bool On = true, string Service = "free", string Address = "", string[]? Places = null);
            public Task InitializeAsync(IExtensionApi tau)
            {
                tau.RegisterSettings(new()
                {
                    Title = "Weather", Description = "Tells the agent what the weather is like.",
                    Fields = ctx =>
                    {
                        var file = Path.Combine(ctx.AgentDir, "weather.json");
                        if (File.Exists(file + ".broken")) throw new InvalidOperationException("The file is not valid.");
                        var c = File.Exists(file) ? JsonSerializer.Deserialize<Config>(File.ReadAllText(file))! : new();
                        Task Save(Config n) { AtomicFile.WriteAllText(file, JsonSerializer.Serialize(n)); return Task.CompletedTask; }
                        List<SettingsField> f =
                        [
                            new ToggleField("on", "Use the weather", "The agent can ask for the weather anywhere.", c.On, (v, _) => Save(c with { On = v })),
                            new ChoiceField("service", "Service", "Where the weather comes from.", c.Service, [new("free", "Without an account"), new("own", "Your own station")], (v, _) => Save(c with { Service = v })),
                        ];
                        if (c.Service == "own") f.Add(new TextField("address", "Address", "Address of your station.", c.Address, (v, _) => v.StartsWith("http") ? Save(c with { Address = v }) : throw new ArgumentException("The address has to start with http.")) { Placeholder = "http://localhost:8080" });
                        f.Add(new SecretField("key", "API key", "Only for more than 100 questions a day.", ctx.Credentials.Get("weather") is not null, (v, ct) => v is null ? ctx.Credentials.DeleteAsync("weather", ct) : ctx.Credentials.ModifyAsync("weather", _ => Task.FromResult<Credential?>(Credential.ApiKey(v)), ct)));
                        f.Add(new ListField("places", "Places", "The agent knows these by name.", c.Places ?? [], (v, _) => Save(c with { Places = [.. v] })) { Placeholder = "Berlin" });
                        f.Add(new ButtonField("test", "Test", "Asks for the weather once.", "Test", _ => c.On ? Task.FromResult<string?>("It works. 21 °C in Berlin.") : throw new InvalidOperationException("The weather is off.")));
                        return f;
                    },
                });
                return Task.CompletedTask;
            }
        }
        """;

    private static Desk Open(AppTheme theme = AppTheme.Light) => new(theme: theme, prepare: d =>
    {
        var dir = Directory.CreateDirectory(Path.Combine(d.Harness.AgentDir, "extensions")).FullName;
        File.WriteAllText(Path.Combine(dir, "weather.cs"), Source);
    });

    /// <summary>What is stored. The extension may replace the file at the same time, so this must not keep it from doing so.</summary>
    private static string Saved(Desk d)
    {
        var file = Path.Combine(d.Harness.AgentDir, "weather.json");
        if (!File.Exists(file)) return "";
        try
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; /* Windows is replacing it. The next look finds it. */ }
    }
    private static T Row<T>(Desk d, string id) where T : FieldRow => (T)d.Main.Settings.Page!.Rows.Single(r => r.Field.Id == id);
    private static void Press(Desk d, PhysicalKey key, RawInputModifiers mod = RawInputModifiers.None) { d.Window.KeyPressQwerty(key, mod); d.Window.KeyReleaseQwerty(key, mod); }
    private static string? Focused(Desk d) => d.Window.FocusManager?.GetFocusedElement() is Control c ? AutomationProperties.GetName(c) ?? c.Name ?? (c as Button)?.Content as string : null;
    private static async Task TabTo(Desk d, string name)
    {
        var seen = new List<string?>();
        for (var i = 0; i < 60 && Focused(d) != name; i++) { seen.Add(Focused(d)); Press(d, PhysicalKey.Tab); await Task.Delay(1); }
        Assert.True(Focused(d) == name, $"Tab does not reach {name}, only {string.Join(", ", seen)}");
    }

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task A_page_is_found_and_changed_with_the_keyboard(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = Open(theme);
        await d.Main.NewSessionAsync(d.Cwd);
        await d.Until(() => d.Main.Settings.HasPages, "the page of the extension");
        Press(d, PhysicalKey.K, OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control);
        d.Window.KeyTextInput("weather");
        await d.Until(() => d.Main.PaletteItems is [{ Title: "Settings of Weather" }, ..], "the page in the search");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => d.Main is { IsSettings: true, Settings.Page.Rows.Count: 5 }, "the page");
        await d.Until(() => Focused(d) == "Weather", "the page in the list to have the keyboard");

        // A switch and a choice are saved at once, and the choice brings one more field.
        await TabTo(d, "Use the weather");
        Press(d, PhysicalKey.Space);
        await d.Until(() => Saved(d).Contains("\"On\":false"), "the switch to be saved");
        await TabTo(d, "Service");
        Press(d, PhysicalKey.ArrowDown);
        await d.Until(() => Saved(d).Contains("\"Service\":\"own\"") && d.Main.Settings.Page!.Rows.Count == 6, "the choice to be saved");
        Assert.Equal("Service", Focused(d));

        // What is wrong stays in the box, and the message takes the place of the description.
        await TabTo(d, "Address");
        d.Window.KeyTextInput("station");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => Row<TextRow>(d, "address") is { IsFailed: true, Note: "The address has to start with http.", Draft: "station" }, "the message");
        await d.ShotAsync($"extension-page-{theme}");
        Press(d, PhysicalKey.Escape);
        Assert.Equal((true, "", "Address of your station."), (d.Main.IsSettings, Row<TextRow>(d, "address").Draft, Row<TextRow>(d, "address").Note));
        d.Window.KeyTextInput(" http://station ");
        Press(d, PhysicalKey.Tab);
        await d.Until(() => Saved(d).Contains("\"http://station\"") && Row<TextRow>(d, "address").Draft == "http://station", "the address to be saved on the way to the next field");

        // A key is never shown, and removing it leaves the keyboard in its field.
        Assert.Equal("API key", Focused(d));
        d.Window.KeyTextInput("secret-1");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => Row<SecretRow>(d, "key") is { IsSet: true, Draft: "" }, "the key to be saved");
        Assert.Equal("secret-1", d.Harness.Models.Credentials.Get("weather")?.Key);
        await TabTo(d, "Remove API key");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => !Row<SecretRow>(d, "key").IsSet && Focused(d) == "API key", "the key to be removed");
        Assert.Null(d.Harness.Models.Credentials.Get("weather"));

        await TabTo(d, "Places");
        d.Window.KeyTextInput("Berlin");
        Press(d, PhysicalKey.Enter);
        d.Window.KeyTextInput("Lviv");
        await TabTo(d, "Test");
        await d.Until(() => Saved(d).Contains("[\"Berlin\",\"Lviv\"]"), "the list to be saved");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => Row<ButtonRow>(d, "test") is { IsFailed: true, Note: "The weather is off." }, "the failed test");
        Row<ToggleRow>(d, "on").IsOn = true;
        await d.Until(() => Saved(d).Contains("\"On\":true"), "the switch");
        Press(d, PhysicalKey.Enter);
        await d.Until(() => Row<ButtonRow>(d, "test") is { IsFailed: false, Message: not null }, "the test");
        await d.ShotAsync($"extension-page-done-{theme}");
    });

    /// <summary>The fields of this extension hold the settings that they were read with, so a change with older ones would undo the one before.</summary>
    [Fact]
    public Task Changes_in_quick_succession_keep_each_other() => TestApp.Run(async () =>
    {
        await using var d = Open();
        await d.Until(() => d.Main.Settings.HasPages, "the page of the extension");
        d.Main.ShowSettingsCommand.Execute(null);
        await d.Main.Settings.ShowPage(d.Main.Settings.Pages[0]);
        Row<ToggleRow>(d, "on").IsOn = false;
        var service = Row<ChoiceRow>(d, "service");
        service.Selected = service.Options.Single(o => o.Value == "own");
        Row<ButtonRow>(d, "test").RunCommand.Execute(null);
        await d.Until(() => Row<ButtonRow>(d, "test").Message is not null && d.Main.Settings.Page!.Rows.Count == 6, "all three");
        Assert.Equal("The weather is off.", Row<ButtonRow>(d, "test").Message);
        Assert.Contains("\"On\":false,\"Service\":\"own\"", Saved(d));
        Assert.False(Row<ToggleRow>(d, "on").IsOn);
    });

    [Fact]
    public Task A_page_comes_and_goes_with_its_extension() => TestApp.Run(async () =>
    {
        await using var d = Open();
        var settings = d.Main.Settings;
        await d.Until(() => settings.HasPages, "the page of the extension");
        d.Main.ShowSettingsCommand.Execute(null);
        await settings.ShowPage(settings.Pages[0]);
        Assert.Equal(5, settings.Page!.Rows.Count);

        // A page that breaks says so, and works again without a restart.
        var broken = Path.Combine(d.Harness.AgentDir, "weather.json.broken");
        File.WriteAllText(broken, "");
        await settings.ShowPage(settings.Pages[0]);
        Assert.Equal("The file is not valid.", settings.Page.Error);
        await d.ShotAsync("extension-page-broken");
        File.Delete(broken);
        await settings.ShowPage(settings.Pages[0]);
        Assert.Equal((null, 5), (settings.Page.Error, settings.Page.Rows.Count));

        // What is typed survives that the extensions are loaded again.
        var row = Row<TextRow>;
        ((ChoiceRow)settings.Page.Rows[1]).Selected = ((ChoiceRow)settings.Page.Rows[1]).Options[1];
        await d.Until(() => settings.Page.Rows.Count == 6, "the address");
        row(d, "address").Draft = "http://new";
        await settings.LoadProvidersAsync();
        await d.Until(() => row(d, "address").Draft == "http://new", "the draft");

        await d.Harness.ListResourcesAsync().ContinueWith(t => t.Result.Single(r => r.Name == "weather").SetEnabled(false));
        await settings.LoadProvidersAsync();
        Assert.Equal((false, SettingsSection.Extensions, null), (settings.HasPages, settings.Section, settings.Page));
    });
}
