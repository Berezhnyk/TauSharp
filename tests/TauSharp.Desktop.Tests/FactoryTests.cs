using System.Diagnostics;
using TauSharp.Desktop.Hosting;
using TauSharp.Factory;
using TauSharp.Hosting;

namespace TauSharp.Desktop.Tests;

public class FactoryTests
{
    [Fact]
    public async Task The_app_runs_jobs_of_other_processes()
    {
        var folder = Directory.CreateTempSubdirectory("tausharp-desk-factory-").FullName;
        try
        {
            await using var harness = new Harness(folder);
            await using var terminal = Host.CreateServices(folder);
            var jobs = terminal.Owned.OfType<FactoryEngine>().Single().Client;
            var id = jobs.Submit(new()
            {
                Plan = new() { Title = "t", Steps = [new() { Name = "work", Task = "Work", Retries = 0 }] }, Request = "t", Directory = folder, Rights = new() { Model = "nowhere/none", Tools = ["write"] },
            }).Id;
            for (var clock = Stopwatch.StartNew(); !jobs.Get(id).Ended && clock.Elapsed < TimeSpan.FromSeconds(20);) await Task.Delay(50);
            Assert.Contains("nowhere/none is not there any more", jobs.Get(id).Steps[0].Last?.Error);
        }
        finally { Directory.Delete(folder, true); }
    }
}
