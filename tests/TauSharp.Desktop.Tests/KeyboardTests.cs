using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using TauSharp.Desktop.Controls;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Desktop.Views;

namespace TauSharp.Desktop.Tests;

/// <summary>Everything that offers options works without a mouse.</summary>
public sealed class KeyboardTests
{
    private static readonly string[] Databases = ["SQLite in memory", "PostgreSQL in a container", "Skip these tests"];

    private static void Press(Desk d, PhysicalKey key, RawInputModifiers mod = RawInputModifiers.None) => d.Window.KeyPressQwerty(key, mod);
    /// <summary>The modifier of the app's shortcuts.</summary>
    private static readonly RawInputModifiers Ctrl = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
    private static Control? Focused(Desk d) => d.Window.FocusManager?.GetFocusedElement() as Control;
    private static bool InQuestion(Desk d) => Focused(d)?.FindAncestorOfType<DialogView>(true) is not null;

    private static async Task<Desk> OpenAsync(AppTheme theme = AppTheme.Light)
    {
        DialogView.Grace = TimeSpan.Zero;
        var d = new Desk(theme: theme);
        await d.Main.NewSessionAsync(d.Cwd);
        await d.Until(() => Focused(d)?.Name == "Input", "the message box to have the keyboard");
        return d;
    }

    [Fact]
    public Task Arrows_and_Enter_answer_a_question() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync(AppTheme.Dark);
        var answer = d.Session.UI.SelectAsync("Which database should the tests use?", Databases);
        await d.Until(() => InQuestion(d), "the question to take the keyboard");
        Press(d, PhysicalKey.ArrowUp);
        Assert.Equal(2, d.Session.CurrentDialog!.Index);
        Press(d, PhysicalKey.ArrowDown);
        Press(d, PhysicalKey.ArrowDown);
        await d.ShotAsync("keys-list");
        Press(d, PhysicalKey.Enter);
        Assert.Equal(Databases[1], await answer);
        await d.Until(() => Focused(d)?.Name == "Input", "the message box to get the keyboard back");
    });

    [Fact]
    public Task Numbers_answer_and_a_second_question_takes_the_keyboard_too() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync();
        var first = d.Session.UI.SelectAsync("First?", Databases);
        var second = d.Session.UI.SelectAsync("Second?", Databases);
        await d.Until(() => InQuestion(d), "the first question");
        Press(d, PhysicalKey.Digit3);
        Assert.Equal(Databases[2], await first);
        await d.Until(() => d.Session.CurrentDialog?.Title == "Second?" && InQuestion(d), "the second question");
        Press(d, PhysicalKey.Escape);
        Assert.Null(await second);
    });

    [Fact]
    public Task A_long_list_is_filtered_by_typing() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync(AppTheme.Dark);
        var models = Enumerable.Range(1, 400).Select(i => $"openrouter/vendor-{i}/model-{i}").Append("openrouter/anthropic/claude-fable-5").Append("openrouter/anthropic/claude-haiku-5").ToList();
        var answer = d.Session.UI.SelectAsync("Which model reads the screen?", models);
        await d.Until(() => Focused(d)?.Name == "Filter", "the filter to have the keyboard");
        await d.ShotAsync("keys-long");
        Press(d, PhysicalKey.PageDown);
        Assert.Equal(6, d.Session.CurrentDialog!.Index);
        d.Window.KeyTextInput("claude");
        Assert.Equal(2, d.Session.CurrentDialog!.Found.Count);
        Assert.Equal(0, d.Session.CurrentDialog.Index);
        Press(d, PhysicalKey.ArrowDown);
        await d.ShotAsync("keys-filter");
        Assert.Equal(1, (await d.FindAsync<ListBox>("List")).SelectedIndex);
        Press(d, PhysicalKey.Enter);
        Assert.Equal("openrouter/anthropic/claude-haiku-5", await answer);
    });

    [Fact]
    public Task A_filter_that_matches_nothing_answers_nothing() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync();
        var answer = d.Session.UI.SelectAsync("Which?", [.. Enumerable.Range(1, 20).Select(i => $"Model {i}")]);
        await d.Until(() => Focused(d)?.Name == "Filter", "the filter");
        d.Window.KeyTextInput("nothing like it");
        Press(d, PhysicalKey.ArrowDown);
        Press(d, PhysicalKey.Enter);
        Assert.False(answer.IsCompleted);
        Press(d, PhysicalKey.Escape);
        Assert.Null(await answer);
    });

    [Fact]
    public Task Yes_and_no_work_with_arrows() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync(AppTheme.Dark);
        var answer = d.Session.UI.ConfirmAsync("Trust this folder?", "It has its own extensions.");
        await d.Until(() => Focused(d) is Button { Content: "Yes" }, "Yes to have the keyboard");
        Press(d, PhysicalKey.ArrowRight);
        Assert.Equal("No", (Focused(d) as Button)?.Content);
        await d.ShotAsync("keys-confirm");
        Press(d, PhysicalKey.Enter);
        Assert.False(await answer);
    });

    [Fact]
    public Task A_question_does_not_interrupt_writing() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync(AppTheme.Dark);
        d.Window.KeyTextInput("half a mess");
        var answer = d.Session.UI.SelectAsync("Which database?", Databases);
        await d.Until(() => d.Session.NeedsYou, "the question");
        await d.ShotAsync("keys-writing");
        d.Window.KeyTextInput("age");
        Assert.Equal("half a message", d.Session.Draft);
        Press(d, PhysicalKey.Tab, RawInputModifiers.Shift);
        Assert.True(InQuestion(d));
        // Letters are no answer, so they go on in the message.
        d.Window.KeyTextInput("s");
        d.Window.KeyTextInput("!");
        Assert.Equal("half a messages!", d.Session.Draft);
        Assert.False(answer.IsCompleted);
        Press(d, PhysicalKey.Tab, RawInputModifiers.Shift);
        Press(d, PhysicalKey.Digit1);
        Assert.Equal(Databases[0], await answer);
    });

    [Fact]
    public Task An_Enter_right_after_the_question_appears_does_not_answer_it() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync();
        DialogView.Grace = TimeSpan.FromMinutes(1);
        var answer = d.Session.UI.SelectAsync("Which database?", Databases);
        await d.Until(() => InQuestion(d), "the question");
        Press(d, PhysicalKey.Enter);
        Press(d, PhysicalKey.Digit2);
        Assert.False(answer.IsCompleted);
        // Choosing with the arrows shows that the question was seen.
        Press(d, PhysicalKey.ArrowDown);
        Press(d, PhysicalKey.Enter);
        Assert.Equal(Databases[1], await answer);
    });

    [Fact]
    public Task Lists_give_the_keyboard_back() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync();
        Press(d, PhysicalKey.M, Ctrl);
        await d.Until(() => Focused(d)?.Name == "Query", "the model list");
        Press(d, PhysicalKey.ArrowDown);
        Press(d, PhysicalKey.Enter);
        await d.Until(() => Focused(d)?.Name == "Input", "the message box after choosing a model");
        Press(d, PhysicalKey.Comma, Ctrl);
        await d.Until(() => Focused(d)?.Classes.Contains("nav") == true, "the sections of the settings");
        Press(d, PhysicalKey.ArrowDown);
        Press(d, PhysicalKey.Enter);
        Assert.Equal(SettingsSection.Model, d.Main.Settings.Section);
        var picker = await d.FindAsync<Button>("DefaultModelButton");
        picker.Focus();
        Press(d, PhysicalKey.Enter);
        await d.Until(() => Focused(d)?.Name == "Query", "the list of default models");
        Press(d, PhysicalKey.Escape);
        await d.Until(() => Focused(d) == picker, "the picker again");
        Press(d, PhysicalKey.Escape);
        await d.Until(() => Focused(d)?.Name == "Input", "the message box after the settings");
    });

    [Fact]
    public Task The_thinking_level_is_chosen_with_arrows() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync();
        var levels = d.Session.ThinkingLevels;
        var now = levels.ToList().IndexOf(d.Session.Conversation!.Session.ThinkingLevel);
        var button = d.Window.GetVisualDescendants().OfType<Button>().Single(b => b.Flyout is Flyout { Content: ItemsControl { Name: "Levels" } });
        button.Focus();
        Press(d, PhysicalKey.Enter);
        Control? InList() => (TopLevel.GetTopLevel(((Flyout)button.Flyout!).Content as Control)?.FocusManager?.GetFocusedElement() ?? Focused(d)) as Control;
        await d.Until(() => Equals(InList()?.DataContext, levels[now]), "the current level to have the keyboard");
        Assert.Equal([levels[now]], InList()!.FindAncestorOfType<ItemsControl>()!.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("current")).Select(b => (Ai.ThinkingLevel)b.DataContext!));
        await Desk.ShotAsync("menu-thinking", TopLevel.GetTopLevel(InList())!);
        var up = now > 0;
        var top = TopLevel.GetTopLevel(InList()!)!;
        top.KeyPressQwerty(up ? PhysicalKey.ArrowUp : PhysicalKey.ArrowDown, RawInputModifiers.None);
        var next = levels[now + (up ? -1 : 1)];
        Assert.Equal(next, InList()?.DataContext);
        top.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        await d.Until(() => d.Session.Conversation!.Session.ThinkingLevel == next, "the new level");
    });

    [Theory]
    [InlineData(AppTheme.Light)]
    [InlineData(AppTheme.Dark)]
    public Task A_drop_down_marks_the_current_choice_and_fills_the_one_with_the_keyboard(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync(theme);
        d.Main.ShowSettingsCommand.Execute(null);
        await d.Main.Settings.ShowCommand.ExecuteAsync(SettingsSection.Model);
        ComboBox? Find() => d.Window.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(c => c.IsEffectivelyVisible && c.ItemsSource == SettingsViewModel.TrustChoices);
        await d.Until(() => Find() is not null, "the drop-down");
        var box = Find()!;
        box.Focus(NavigationMethod.Tab);
        await d.ShotAsync($"select-closed-{theme}".ToLowerInvariant());
        Press(d, PhysicalKey.Enter);
        await d.Until(() => box.ContainerFromIndex(box.SelectedIndex) is ComboBoxItem { IsFocused: true }, "the current choice to have the keyboard");
        var items = Enumerable.Range(0, box.ItemCount).Select(i => (ComboBoxItem)box.ContainerFromIndex(i)!).ToList();
        var now = box.SelectedIndex;
        var next = now == 0 ? 1 : now - 1;
        TopLevel.GetTopLevel(items[0])!.KeyPressQwerty(now == 0 ? PhysicalKey.ArrowDown : PhysicalKey.ArrowUp, RawInputModifiers.None);
        await d.Until(() => items[next].IsFocused, "the next choice");
        await Desk.ShotAsync($"select-open-{theme}".ToLowerInvariant(), TopLevel.GetTopLevel(items[0])!);
        Assert.Equal([now], Indexes(i => i.GetVisualDescendants().OfType<Icon>().Single().IsVisible));
        Assert.True(d.Window.TryFindResource("Pressed", d.Window.ActualThemeVariant, out var fill));
        Assert.Equal([next], Indexes(i => i.GetVisualDescendants().OfType<ContentPresenter>().First().Background == fill));
        IEnumerable<int> Indexes(Func<ComboBoxItem, bool> which) => Enumerable.Range(0, items.Count).Where(i => which(items[i]));
    });

    [Fact]
    public Task Switching_an_extension_does_not_move_the_page() => TestApp.Run(async () =>
    {
        await using var d = await OpenAsync(AppTheme.Dark);
        d.Main.ShowSettingsCommand.Execute(null);
        var settings = d.Main.Settings;
        await settings.ShowCommand.ExecuteAsync(SettingsSection.Extensions);
        ToggleSwitch? Find() => d.Window.GetVisualDescendants().OfType<ToggleSwitch>().FirstOrDefault(t => t.IsEffectivelyVisible && t.DataContext is ResourceRow { Name: "mcp" });
        await d.Until(() => Find() is { Bounds.Height: > 0 }, "the switch");
        var toggle = Find()!;
        toggle.Focus(NavigationMethod.Tab);
        await d.ShotAsync("extensions-before");
        var before = toggle.TranslatePoint(default, d.Window);
        toggle.IsChecked = false;
        var note = await d.FindAsync<Border>("ReloadNote");
        await d.Until(() => note is { IsEffectivelyVisible: true, Bounds.Width: > 0 }, "the note");
        await d.ShotAsync("extensions-after");
        Assert.Equal(before, Find()!.TranslatePoint(default, d.Window));
        settings.ReloadSessionsCommand.Execute(null);
        await d.Until(() => !note.IsEffectivelyVisible, "the note to go");
        Assert.Equal(before, Find()!.TranslatePoint(default, d.Window));
    });
}
