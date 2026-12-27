using TauSharp.Remote;

namespace TauSharp.Mobile.Tests;

public sealed class ServeTests
{
    /// <summary>The computer's side of eng/iphone-test.sh and eng/android-test.sh, for an app that runs somewhere else. It tells what it sees with files.</summary>
    [Fact]
    public Task A_phone_outside_connects_and_comes_back() => TestApp.Run(async () =>
    {
        if (Environment.GetEnvironmentVariable("TAUSHARP_SERVE") is not { Length: > 0 } folder) return;
        void Tell(string what, string text = "") { File.WriteAllText(Path.Combine(folder, what + ".new"), text); File.Move(Path.Combine(folder, what + ".new"), Path.Combine(folder, what), true); }
        await using var p = new Pair();
        await p.Desk.StartAsync();
        var session = (await p.Desk.NewSessionAsync(p.Cwd))!;
        while (session.IsOpening) await Task.Delay(100);
        // The scripts open one of them.
        var files = Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Samples"));
        foreach (var f in files) File.Copy(f, Path.Combine(p.Cwd, Path.GetFileName(f)));
        p.Model.Reply($"Here are {string.Join(", ", files.Select(f => $"`{Path.GetFileName(f)}`"))}.");
        Assert.Null(session.SendFromPhone("Show me the files", Extensibility.MessageDelivery.Steer));
        await p.Desk.Phones.SetAsync(true);
        Tell("link", p.Desk.Phones.NewLink([Environment.GetEnvironmentVariable("TAUSHARP_SERVE_HOST") ?? "127.0.0.1"])!.ToString());
        async Task Wait(Func<bool> done) { while (!done()) await Task.Delay(100); }
        KnownPhone Phone() => p.Desk.Phones.Phones.Single();
        await Wait(() => p.Desk.Phones.Phones.Count == 1 && p.Desk.Phones.IsConnected(Phone()));
        Tell("connected");
        await Wait(() => !p.Desk.Phones.IsConnected(Phone()));
        Tell("gone");
        await Wait(() => p.Desk.Phones.IsConnected(Phone()));
        Tell("back");
        bool IsDone() => File.Exists(Path.Combine(folder, "done"));
        await Wait(() => IsDone() || !p.Desk.Phones.IsConnected(Phone()));
        Tell("away");
        await Wait(() => IsDone() || p.Desk.Phones.IsConnected(Phone()));
        Tell("again");
        await Wait(IsDone);
    });
}
