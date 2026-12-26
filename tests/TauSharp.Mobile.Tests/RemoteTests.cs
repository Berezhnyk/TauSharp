using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using TauSharp.Remote;

namespace TauSharp.Mobile.Tests;

/// <summary>Who gets in, and what happens to a connection.</summary>
public sealed class RemoteTests
{
    private static readonly string[] Here = ["127.0.0.1"];

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
    }

    /// <summary>Answers a text with the same text.</summary>
    private sealed class Echo(IPhone phone) : IPhoneSession
    {
        public Task ReceiveAsync(ToComputer message) { if (message is Say s) phone.Send(new Returned(1, s.Text)); return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static RemoteServer Start(PhoneFile? file = null, TimeProvider? time = null, Action<PhoneFile>? save = null)
    {
        var s = new RemoteServer(file ?? PhoneFile.Empty with { Port = 0 }, save ?? (_ => { }), "Desk", "1.0", p => new Echo(p)) { Time = time ?? TimeProvider.System };
        s.Start();
        return s;
    }

    private static async Task<RefusalReason> RefusedAsync(Func<Task> connect) => (await Assert.ThrowsAsync<RefusedException>(connect)).Reason;

    [Fact]
    public async Task A_phone_pairs_once_and_comes_back_with_its_key()
    {
        await using var server = Start();
        var link = PairingLink.Parse(server.NewLink(Here).ToString())!;
        var (client, computer) = await RemoteClient.PairAsync(link, "My\n iPhone");
        Assert.Equal("Desk", computer.Name);
        Assert.Equal("My iPhone", Assert.Single(server.File.Phones).Name);
        Assert.DoesNotContain(computer.Key, JsonSerializer.Serialize(server.File, RemoteJson.Default.PhoneFile));

        var received = Channel.CreateUnbounded<ToPhone>();
        var listening = client.ListenAsync(m => received.Writer.TryWrite(m));
        await client.SendAsync(new Say(1, "Hello, größer 🙂", false));
        Assert.Equal(new Returned(1, "Hello, größer 🙂"), await received.Reader.ReadAsync(new CancellationTokenSource(10_000).Token));

        // The code is used up, also for the same phone.
        Assert.Equal(RefusalReason.CodeExpired, await RefusedAsync(() => RemoteClient.PairAsync(link, "Other")));
        // A second connection of the same phone replaces the first.
        var (again, _) = await RemoteClient.ReconnectAsync(computer, "iPhone");
        await listening.WaitAsync(TimeSpan.FromSeconds(10));
        listening = again.ListenAsync(_ => { });
        // Removing it ends the connection and the key.
        server.Remove(computer.Phone);
        await listening.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(RefusalReason.Removed, await RefusedAsync(() => RemoteClient.ReconnectAsync(computer, "iPhone")));
    }

    [Fact]
    public async Task A_code_ends_after_a_while_and_when_it_is_hidden()
    {
        var clock = new Clock();
        await using var server = Start(time: clock);
        var link = server.NewLink(Here);
        clock.Ahead = RemoteServer.CodeLasts + TimeSpan.FromSeconds(1);
        Assert.Equal(RefusalReason.CodeExpired, await RefusedAsync(() => RemoteClient.PairAsync(link, "iPhone")));
        link = server.NewLink(Here);
        server.CancelLink();
        Assert.Equal(RefusalReason.CodeExpired, await RefusedAsync(() => RemoteClient.PairAsync(link, "iPhone")));
        Assert.Equal(RefusalReason.CodeExpired, await RefusedAsync(() => RemoteClient.PairAsync(server.NewLink(Here) with { Code = Secrets.NewCode() }, "iPhone")));
        Assert.Empty(server.File.Phones);
    }

    [Fact]
    public async Task Another_computer_at_the_same_address_learns_nothing()
    {
        await using var server = Start();
        var link = server.NewLink(Here) with { Fingerprint = Secrets.Hash("another certificate") };
        await Assert.ThrowsAsync<UnreachableException>(() => RemoteClient.PairAsync(link, "iPhone"));
        Assert.Empty(server.File.Phones);
    }

    [Fact]
    public async Task A_wrong_key_does_not_come_in()
    {
        await using var server = Start();
        var (client, computer) = await RemoteClient.PairAsync(server.NewLink(Here), "iPhone");
        await client.DisposeAsync();
        Assert.Equal(RefusalReason.Removed, await RefusedAsync(() => RemoteClient.ReconnectAsync(computer with { Key = Secrets.NewKey() }, "iPhone")));
    }

    [Fact]
    public async Task Phones_come_back_after_a_restart()
    {
        var kept = PhoneFile.Empty;
        SavedComputer computer;
        await using (var first = Start(save: f => kept = f))
        {
            (var client, computer) = await RemoteClient.PairAsync(first.NewLink(Here), "iPhone");
            await client.DisposeAsync();
        }
        await Assert.ThrowsAsync<UnreachableException>(() => RemoteClient.ReconnectAsync(computer with { Hosts = Here }, "iPhone"));
        var read = JsonSerializer.Deserialize(JsonSerializer.Serialize(kept, RemoteJson.Default.PhoneFile), RemoteJson.Default.PhoneFile)!;
        await using var second = Start(read);
        var (back, _) = await RemoteClient.ReconnectAsync(computer, "iPhone");
        await back.DisposeAsync();
    }

    [Theory]
    [InlineData("192.168.1.20", true), InlineData("10.0.0.1", true), InlineData("172.20.1.1", true), InlineData("100.101.102.103", true), InlineData("127.0.0.1", true), InlineData("::ffff:192.168.1.20", true)]
    [InlineData("fd7a:115c:a1e0::1", true), InlineData("fe80::1", true), InlineData("8.8.8.8", false), InlineData("172.32.0.1", false), InlineData("100.128.0.1", false), InlineData("2001:db8::1", false), InlineData("::ffff:8.8.8.8", false)]
    public void Only_private_networks_and_Tailscale_are_near(string address, bool near) => Assert.Equal(near, Network.IsNear(IPAddress.Parse(address)));

    [Theory]
    [InlineData(null), InlineData(""), InlineData("https://example.com"), InlineData("tausharp://pair"), InlineData("tausharp://pair?h=a&p=99999&f=x&c=y"), InlineData("tausharp://other?h=a&p=1&f=x&c=y")]
    public void Other_links_are_refused(string? text) => Assert.Null(PairingLink.Parse(text));

    [Fact]
    public void A_link_keeps_unusual_names()
    {
        var link = new PairingLink("Büro & Küche", ["192.168.1.2", "büro-pc.local"], 47611, Secrets.Hash("x"), Secrets.NewCode());
        var read = PairingLink.Parse($" {link}\n")!;
        Assert.Equal(link.Hosts, read.Hosts);
        Assert.Equal(link, read with { Hosts = link.Hosts });
    }
}
