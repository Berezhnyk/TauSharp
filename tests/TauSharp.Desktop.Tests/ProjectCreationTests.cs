using TauSharp.Desktop.Hosting;
using TauSharp.Desktop.ViewModels;

namespace TauSharp.Desktop.Tests;

public sealed class ProjectCreationTests
{
    [Fact]
    public Task Creation_shows_and_validates_the_folder() => TestApp.Run(async () =>
    {
        await using var d = new Desk();
        var main = d.Main;

        main.NameProjectCommand.Execute(null);
        Assert.True(main.IsNamingProject);
        // No session or folder is open yet, so there is nothing to guess: the form says so instead of hiding a guess.
        Assert.Equal("", main.NewProjectFolder);

        main.NewProjectName = "Shop";
        main.NewProjectFolder = Path.Combine(d.Root, "gone");
        await main.CreateProjectCommand.ExecuteAsync(null);
        Assert.Contains("does not exist", main.Problem);
        Assert.True(main.IsNamingProject);
        Assert.Empty(main.Projects);

        main.PickProjectFolder = () => Task.FromResult<string?>(d.Cwd);
        await main.BrowseProjectFolderCommand.ExecuteAsync(null);
        Assert.Equal(d.Cwd, main.NewProjectFolder);

        await main.CreateProjectCommand.ExecuteAsync(null);
        Assert.False(main.IsNamingProject);
        await d.Until(() => main.Projects.Any(p => p.Name == "Shop"), "the new project");
        Assert.Equal(d.Cwd, main.Projects.Single(p => p.Name == "Shop").Folder);
        await d.Until(() => main.Session?.Subheading.Contains(d.Cwd) == true, "the opened project to show its full folder");
        Assert.Contains("~/.tausharp/agent/projects", main.Session!.Subheading);
    });

    [Fact]
    public Task Reopening_a_project_whose_folder_is_gone_says_so_instead_of_opening_the_home_folder() => TestApp.Run(async () =>
    {
        var work = Path.Combine(Directory.GetCurrentDirectory(), "tausharp-test-missing-folder");
        Directory.CreateDirectory(work);
        try
        {
            await using var d = new Desk(prepare: d => d.Harness.Projects.Create("Shop", null, [work]));
            await d.Until(() => d.Main.Projects.Any(p => p.Name == "Shop"), "the project");
            Directory.Delete(work);
            var before = d.Main.Session;
            await d.Main.OpenProjectCommand.ExecuteAsync(d.Main.Projects.Single(p => p.Name == "Shop"));
            Assert.Contains("no longer exists", d.Main.Problem);
            Assert.Same(before, d.Main.Session);
        }
        finally { if (Directory.Exists(work)) Directory.Delete(work); }
    });
}
