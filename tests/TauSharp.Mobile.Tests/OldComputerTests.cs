using Avalonia.Threading;
using TauSharp.Mobile.ViewModels;
using TauSharp.Remote;

namespace TauSharp.Mobile.Tests;

/// <summary>TestFlight updates the app alone, so it also has to work with TauSharp 0.1.6 on the computer, which lets a phone choose nothing.</summary>
public sealed class OldComputerTests
{
    private sealed class Phone : IPhonePlatform
    {
        private string? _secret;
        public string Name => "Test phone";
        public string? Load() => _secret;
        public void Save(string? secret) => _secret = secret;
        public string FileFolder { get; } = Path.Combine(Path.GetTempPath(), "tausharp-old-computer");
        public void Show(string path) { }
    }

    /// <summary>Takes a message only after the session is open, and knows no fields that came later.</summary>
    private sealed class Computer016(IPhone phone, List<ToComputer> heard) : IPhoneSession
    {
        private int _view;

        public async Task ReceiveAsync(ToComputer message)
        {
            lock (heard) heard.Add(message);
            switch (message)
            {
                case StartNew n:
                    State(_view = n.View, true);
                    await Task.Delay(150);
                    State(_view, false);
                    break;
                case Say s:
                    phone.Send(new Heard(s.Number));
                    phone.Send(new Items(_view, false, [new(1, ItemKind.You, s.Text), new(2, ItemKind.Text, "Hello.")]));
                    break;
            }
        }

        private void State(int view, bool isOpening) => phone.Send(new ConversationState(view, "s1", "New session", "shop", "Large", isOpening, false, null, false, [], null, null, null, null));
        public void Greet() => phone.Send(new Overview([], new(null, "Conversations", [new("c1", RowKind.Conversation, "Talk", "2 h", false, false, false, 0), new("c2", RowKind.Conversation, "New conversation", "", false, false, false, 0)]), [new("f1", "shop", [new("s2", RowKind.Session, "Fix", "1 h", false, true, false, 0)])], true));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public Task Writing_works_without_a_choice_of_models() => TestApp.Run(async () =>
    {
        var heard = new List<ToComputer>();
        await using var server = new RemoteServer(PhoneFile.Empty with { Port = 0 }, _ => { }, "Desk", "0.1.6", p => { var s = new Computer016(p, heard); s.Greet(); return s; });
        server.Start();
        var app = new AppViewModel(new Phone());
        async Task Until(Func<bool> done) { for (var i = 0; !done(); i++) { Assert.True(i < 500, "Timed out"); Dispatcher.UIThread.RunJobs(); await Task.Delay(20); } }
        app.OpenLink(server.NewLink(["127.0.0.1"]).ToString());
        await app.PairCommand.ExecuteAsync(null);
        await Until(() => !app.Home.IsLoading);
        // The app says what is missing.
        Assert.Equal(("Choose a model", null), (app.Home.ModelName, app.Home.EffortName));
        app.Home.ChooseModelCommand.Execute(null);
        Assert.StartsWith("TauSharp on Desk is older than this app.", app.Sheet!.Note);
        Assert.False(app.Sheet.IsEmpty);
        Assert.True(app.GoBack());
        Assert.Equal(["Fix", "Talk"], app.Home.Recent.Select(r => r.Title));

        Assert.True(app.Home is { HidesArchive: true, HasArchived: false });

        app.Home.ChoosePlaceCommand.Execute(null);
        app.Sheet!.Rows.OfType<SheetRow>().Single(r => r.Name == "shop").Pick.Execute(null);
        app.Home.Draft = "Hi";
        app.Home.SendCommand.Execute(null);
        Assert.Equal((Page.Conversation, "Hi"), (app.Page, app.Conversation.First));
        await Until(() => app.Conversation.Items.Count == 2);
        Assert.Null(app.Conversation.First);
        Assert.Equal(("shop", "Large"), (app.Conversation.Place, app.Conversation.ModelName));
        lock (heard) Assert.Equal([new StartNew(1, "f1"), new Say(Assert.IsType<Say>(heard[1]).Number, "Hi", false)], heard);
        app.Pause();
    });
}
