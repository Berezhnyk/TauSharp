using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using TauSharp.CodingAgent;
using TauSharp.Hosting;
using TauSharp.Projects;
using static TauSharp.Factory.Tests.Fixture;

namespace TauSharp.Factory.Tests;

/// <summary>The real program, with a scripted model.</summary>
public class ProcessTests
{
    /// <summary>A folder with settings, and a git repository with a release.</summary>
    private sealed class Home : IAsyncDisposable
    {
        public readonly string Base = Directory.CreateTempSubdirectory("tausharp-process-").FullName;
        public readonly ModelServer Local = new(), Cloud = new();
        public readonly List<Program> Programs = [];
        public string AgentDir => Path.Combine(Base, "agent");
        public string Work => Path.Combine(Base, "work");

        public async Task<Home> CreateAsync()
        {
            Directory.CreateDirectory(AgentDir);
            Directory.CreateDirectory(Work);
            static JsonObject Provider(ModelServer s, params string[] ids) => new() { ["baseUrl"] = s.Url + "/v1", ["api"] = "openai-completions", ["apiKey"] = "k", ["models"] = new JsonArray([.. ids.Select(i => (JsonNode)new JsonObject { ["id"] = i, ["contextWindow"] = 100_000 })]) };
            File.WriteAllText(Path.Combine(AgentDir, "models.json"), new JsonObject { ["providers"] = new JsonObject { ["home"] = Provider(Local, "small", "big:cloud"), ["sky"] = Provider(Cloud, "large") } }.ToJsonString());
            File.WriteAllText(Path.Combine(AgentDir, "settings.json"), """{"defaultProvider":"home","defaultModel":"small","factory":{"localProviders":["home","router"]}}""");
            File.WriteAllText(Path.Combine(Work, "CHANGELOG.md"), "# Log\n\n## 1.0.0\n\n- First\n");
            foreach (var args in new string[][] { ["init", "-q"], ["config", "gc.auto", "0"], ["config", "maintenance.auto", "false"], ["add", "."], ["commit", "-qm", "First"], ["tag", "v1.0.0"] })
            {
                var (code, _, error) = await Command.RunAsync("git", ["-C", Work, "-c", "user.name=t", "-c", "user.email=t@example.com", .. args]);
                Assert.True(code == 0, error);
            }
            return this;
        }

        public Program Start(params string[] args) { var p = new Program(this, args); Programs.Add(p); return p; }
        public FactoryClient Jobs() => new FactoryEngine(new() { Root = Path.Combine(AgentDir, "factory"), Sessions = new FakeAgents(), Runner = new(), CodeSteps = ReleaseWriteUp.CodeSteps() }).Client;

        public async ValueTask DisposeAsync()
        {
            foreach (var p in Programs) p.Kill();
            Local.Dispose(); Cloud.Dispose();
            await Task.Yield();
            ProjectCatalog.DeleteTree(Base);
        }
    }

    private sealed class Program
    {
        private readonly Process _process;
        public readonly ConcurrentQueue<string> Output = new();

        public Program(Home home, string[] args)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath is { } p && Path.GetFileNameWithoutExtension(p) == "dotnet" ? p : Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } root ? root : "", "dotnet"))
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = home.Work, UseShellExecute = false, CreateNoWindow = true,
            };
            foreach (var a in new[] { Path.Combine(AppContext.BaseDirectory, "tausharp.dll") }.Concat(args)) start.ArgumentList.Add(a);
            start.Environment["TAUSHARP_AGENT_DIR"] = home.AgentDir;
            start.Environment["NO_PROXY"] = "127.0.0.1";
            _process = Process.Start(start)!;
            _process.OutputDataReceived += (_, e) => { if (e.Data is not null) Output.Enqueue(e.Data); };
            _process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Output.Enqueue(e.Data); };
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }
        public void Say(string message) { _process.StandardInput.WriteLine(new JsonObject { ["type"] = "prompt", ["message"] = message }.ToJsonString()); _process.StandardInput.Flush(); }
        public void CloseInput() => _process.StandardInput.Close();
        public Task Shows(string text) => Within(() => Output.Any(l => l.Contains(text)), () => $"\"{text}\" in:\n{string.Join('\n', Output)}");
        public Task ExitAsync() => Within(() => _process.HasExited, () => $"the end of:\n{string.Join('\n', Output)}");
        public void Kill() { try { _process.Kill(); _process.WaitForExit(); } catch (InvalidOperationException) { } }
    }

    private static async Task Within(Func<bool> done, Func<string> what)
    {
        for (var clock = Stopwatch.StartNew(); !done(); await Task.Delay(30))
            if (clock.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException($"Never happened: {what()}");
    }

    [Fact]
    public async Task One_process_submits_answers_and_cancels_what_another_runs()
    {
        await using var home = await new Home().CreateAsync();
        var owner = home.Start("--mode", "rpc");
        owner.Say("/factory run ASK before you start");
        await owner.Shows("Which one?");
        var terminal = home.Start("--mode", "rpc");
        terminal.Say("/factory answer 1 the red one");
        await owner.Shows("made 0");
        terminal.Say("/factory run ASK as well");
        await terminal.Shows("Which one?");
        terminal.Say("/factory cancel 2");
        await terminal.Shows("[cancelled]");
        terminal.Say("/factory jobs");
        await terminal.Shows("1  ASK before you start [succeeded]");
        Assert.Contains(home.Local.Requests, r => r.Contains("the red one"));
    }

    /// <summary>FACTORY_KILLS raises the number.</summary>
    [Fact]
    public async Task Killed_programs_lose_and_repeat_no_result()
    {
        var kills = int.TryParse(Environment.GetEnvironmentVariable("FACTORY_KILLS"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 3;
        await using var home = await new Home().CreateAsync();
        home.Local.DelayMs = 400;
        using var jobs = home.Jobs();
        var plan = await ReleaseWriteUp.Workflow.Plan(new(home.Work, "1.0.0"), default);
        var ids = new List<long>();
        var during = new List<string>();
        void Answer()
        {
            foreach (var j in jobs.Jobs(onlyOpen: true))
                foreach (var q in j.Open.Where(q => q.Kind == QuestionKind.Recover))
                    try { jobs.Answer(j.Id, "Continue", q.Id); } catch (FactoryException) { } // Answered already.
        }
        for (var i = 0; i < kills; i++)
        {
            if (jobs.Jobs(onlyOpen: true).Count == 0)
                ids.Add(jobs.Submit(new() { Plan = plan, Request = "x", Directory = home.Work, Rights = new() { Model = "home/small", Tools = ["read", "write", "bash"] } }).Id);
            var p = home.Start("--mode", "rpc");
            // From the moment it works on jobs, so that the kill meets a job and not the start of the program.
            var before = jobs.Version;
            await Within(() => jobs.Version != before, () => string.Join('\n', p.Output));
            Answer();
            await Task.Delay(Random.Shared.Next(0, 1500));
            p.Kill();
            during.Add(string.Join(",", jobs.Get(ids[^1]).Steps.Select(s => $"{s.Name}={s.State}")));
        }
        home.Start("--mode", "rpc");
        await Within(() => { Answer(); return jobs.Jobs(onlyOpen: true).Count == 0; }, () => string.Join("\n\n", jobs.Jobs().Select(j => JobView.Details(j, [], jobs.Events(j.Id)))));
        foreach (var id in ids)
        {
            var job = jobs.Get(id);
            Assert.True(job.State == JobState.Succeeded, JobView.Details(job, [], jobs.Events(id)));
            Assert.All(job.Steps, s => Assert.Single(s.Attempts, a => a.State == AttemptState.Succeeded));
            Assert.All(job.Steps, s => Assert.Equal(AttemptState.Succeeded, s.Last!.State));
            var files = jobs.Artifacts(job);
            Assert.Equal(13, files.Count);
            Assert.All(files, a => Assert.Equal(a.Hash, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(a.Path)))));
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{kills} kills, {ids.Count} jobs, {ids.Sum(i => jobs.Get(i).Steps.Sum(s => s.Attempts.Count))} attempts\n{string.Join('\n', during)}");
    }

    [Fact]
    public async Task A_job_without_cloud_models_sends_nothing_there()
    {
        await using var home = await new Home().CreateAsync();
        Directory.CreateDirectory(Path.Combine(home.AgentDir, "extensions"));
        File.WriteAllText(Path.Combine(home.AgentDir, "extensions", "router.cs"), """
            public class Router : IExtension
            {
                public Task InitializeAsync(IExtensionApi tau)
                {
                    tau.RegisterVirtualModel(new("router", "auto", "Auto", (request, ctx) => Task.FromResult(new VirtualModelRoute(ctx.Models.All.First(m => m.Key == "sky/large")))));
                    return Task.CompletedTask;
                }
            }
            """);
        await using var services = Host.CreateServices(home.AgentDir);
        var engine = services.Owned.OfType<FactoryEngine>().Single();
        engine.Start();
        Job Run(string model, bool noCloud) => engine.Client.Submit(new()
        {
            Plan = new() { Title = "t", Steps = [new() { Name = "work", Task = "Work", Retries = 0 }] }, Request = "t", Directory = home.Base, Rights = new() { Model = model, NoCloudModels = noCloud, Tools = ["write"] },
        });
        async Task<Job> Ends(Job job) { await Within(() => engine.Client.Get(job.Id).Ended, () => "the end"); return engine.Client.Get(job.Id); }

        Assert.Contains("not marked as local", Assert.Throws<FactoryException>(() => Run("sky/large", true)).Message);
        Assert.Contains("runs in the cloud", Assert.Throws<FactoryException>(() => Run("home/big:cloud", true)).Message);
        var routed = await Ends(Run("router/auto", true));
        Assert.Equal(JobState.Failed, routed.State);
        Assert.Contains("sky is not marked as local", routed.Steps[0].Last!.Error);
        Assert.Equal(JobState.Succeeded, (await Ends(Run("home/small", true))).State);
        Assert.Empty(home.Cloud.Requests);
        Assert.NotEmpty(home.Local.Requests);
        var open = await Ends(Run("sky/large", false)); // The same server answers a job that may use it.
        Assert.True(open.State == JobState.Succeeded, JobView.Details(open, [], []));
        Assert.NotEmpty(home.Cloud.Requests);
        Assert.Equal(JobState.Succeeded, (await Ends(Run("router/auto", false))).State);
    }

    [Fact]
    public async Task Chat_works_with_a_broken_database()
    {
        await using var home = await new Home().CreateAsync();
        Directory.CreateDirectory(Path.Combine(home.AgentDir, "factory"));
        File.WriteAllText(Path.Combine(home.AgentDir, "factory", FactoryStore.FileName), new string('x', 5000));
        var p = home.Start("--mode", "rpc");
        p.Say("Hello");
        await p.Shows("\"ok\"");
        p.Say("/factory jobs");
        await p.Shows("Factory is off");
    }

    [Fact]
    public async Task Print_mode_waits_for_the_job()
    {
        await using var home = await new Home().CreateAsync();
        var p = home.Start("-p", "/factory run --wait --no-cloud release-write-up 1.0.0");
        p.CloseInput();
        await p.ExitAsync();
        await p.Shows("Write up release 1.0.0 [succeeded]");
        await p.Shows("without cloud models");
        await p.Shows("report.md");
    }
}
