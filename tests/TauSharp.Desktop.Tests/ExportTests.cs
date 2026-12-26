using System.Text;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using TauSharp.Ai;
using TauSharp.CodingAgent;
using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;
using TauSharp.Desktop.Views;

namespace TauSharp.Desktop.Tests;

public sealed class ExportTests
{
    private sealed class Saved : MemoryStream { public string Text => Encoding.UTF8.GetString(ToArray()); }

    [Theory, InlineData(AppTheme.Light), InlineData(AppTheme.Dark)]
    public Task A_conversation_is_exported_open_or_closed(AppTheme theme) => TestApp.Run(async () =>
    {
        await using var d = new Desk(theme: theme);
        await d.Main.NewSessionAsync(d.Cwd);
        var button = await d.FindAsync<Button>("ExportConversation");
        Assert.False(button.IsVisible); // Nothing was said yet.
        Assert.False(d.Main.CanExport(d.Main.AllRows.Single()));
        d.Model.Call("bash", new JsonObject { ["command"] = "echo 14 tests passed" }).Reply("All **14** tests pass.");
        d.Send("Run the tests: all of them?");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(t => t.Text.Contains("14")), "the answer");
        await d.Idle();
        await d.Until(() => button.IsVisible && d.Main.AllRows.Single().Saved is not null, "the saved session");

        var (saved, format, suggested) = (new Saved(), ExportFormat.Markdown, "");
        d.Main.PickExportFile = name => { suggested = name; return Task.FromResult<ExportTarget?>(new(name + ".md", Path.Combine(d.Root, name + ".md"), format, () => Task.FromResult<Stream>(saved = new()))); };
        button.Command!.Execute(null);
        await d.Until(() => d.Main.Exported is not null, "the export");
        Assert.Equal("Run the tests all of them", suggested);
        Assert.Contains("All **14** tests pass.", saved.Text);
        Assert.Contains("echo 14 tests passed", saved.Text);
        await d.ShotAsync($"exported-{theme}");
        var open = saved.Text;

        var items = d.Session.Items.Count;
        d.Main.DismissExportedCommand.Execute(null);
        d.Send("/export");
        await d.Until(() => d.Main.Exported is not null, "the export by command");
        Assert.Equal(open, saved.Text);
        Assert.Equal(items, d.Session.Items.Count); // The conversation stays as it was.

        var row = d.Main.AllRows.Single();
        await d.Main.CloseSessionCommand.ExecuteAsync(row);
        row = d.Main.AllRows.Single();
        Assert.False(row.IsOpen);
        await d.Main.ExportCommand.ExecuteAsync(row);
        Assert.Equal(open, saved.Text);
        format = ExportFormat.WebPage;
        await d.Main.ExportCommand.ExecuteAsync(row);
        Assert.StartsWith("<!DOCTYPE html>", saved.Text);

        d.Main.PickExportFile = _ => Task.FromResult<ExportTarget?>(null);
        await d.Main.ExportCommand.ExecuteAsync(row);
        Assert.True(d.Main is { Exported: null, Problem: null });
        d.Main.PickExportFile = name => Task.FromResult<ExportTarget?>(new(name, null, format, () => throw new IOException("The disk is full.")));
        await d.Main.ExportCommand.ExecuteAsync(row);
        Assert.Equal("The conversation could not be exported: The disk is full.", d.Main.Problem);
    });

    [Fact]
    public Task A_project_exports_the_conversation_with_its_coordinator() => TestApp.Run(async () =>
    {
        await using var d = new Desk(prepare: d => d.Harness.Projects.Create("Shop", null, [d.Cwd]));
        var row = d.Main.Projects.Single();
        Assert.False(d.Main.CanExport(row));
        await d.Main.OpenProjectCommand.ExecuteAsync(row);
        d.Model.Reply("I'll split that into two threads.");
        d.Send("Add a checkout");
        await d.Until(() => d.Session.Items.OfType<TextItem>().Any(), "the answer");
        await d.Idle();
        Assert.True(d.Main.CanExport(row));
        var saved = new Saved();
        d.Main.PickExportFile = name => { Assert.Equal("Shop", name); return Task.FromResult<ExportTarget?>(new("Shop.md", null, ExportFormat.Markdown, () => Task.FromResult<Stream>(saved))); };
        await d.Main.ExportCommand.ExecuteAsync(row);
        Assert.Contains("Add a checkout", saved.Text);
        Assert.Contains("I'll split that into two threads.", saved.Text);
    });
}
