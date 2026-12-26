using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;

namespace TauSharp.Remote;

/// <summary>The computer answered and said no.</summary>
public sealed class RefusedException(RefusalReason reason) : Exception($"The computer refused: {reason}") { public RefusalReason Reason => reason; }

/// <summary>The computer did not answer at any of its addresses.</summary>
public sealed class UnreachableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The phone's side of a connection.</summary>
public sealed class RemoteClient : IAsyncDisposable
{
    private const int Limit = 32_000_000;
    private readonly Socket _socket;
    private readonly MessageStream<ToPhone, ToComputer> _stream;
    private readonly CancellationTokenSource _end = new();

    private RemoteClient(Socket socket, MessageStream<ToPhone, ToComputer> stream) => (_socket, _stream) = (socket, stream);

    /// <summary>Uses a QR code. The result is what the phone must keep to come back.</summary>
    public static async Task<(RemoteClient Client, SavedComputer Computer)> PairAsync(PairingLink link, string phoneName, CancellationToken ct = default)
    {
        var (client, welcome) = await ConnectAsync(link.Hosts, link.Port, link.Fingerprint, new Hello(Protocol.Version, "", phoneName, Code: link.Code), ct);
        if (welcome.Key?.Split('.', 2) is not [var id, var key]) { await client.DisposeAsync(); throw new ProtocolException("The computer gave no key."); }
        return (client, new(welcome.Computer, Merge(welcome.Hosts, link.Hosts), link.Port, link.Fingerprint, id, key));
    }

    /// <summary>Comes back to a known computer. The result has the addresses that it has now.</summary>
    public static async Task<(RemoteClient Client, SavedComputer Computer)> ReconnectAsync(SavedComputer computer, string phoneName, CancellationToken ct = default)
    {
        var (client, welcome) = await ConnectAsync(computer.Hosts, computer.Port, computer.Fingerprint, new Hello(Protocol.Version, computer.Phone, phoneName, Key: computer.Key), ct);
        return (client, computer with { Name = welcome.Computer, Hosts = Merge(welcome.Hosts, computer.Hosts) });
    }

    /// <summary>New addresses first. Earlier ones stay for a while, because Tailscale may only be off for the moment.</summary>
    private static List<string> Merge(IReadOnlyList<string> now, IReadOnlyList<string> before) => [.. now.Concat(before).Distinct().Take(8)];

    private static async Task<(RemoteClient, Welcome)> ConnectAsync(IReadOnlyList<string> hosts, int port, string fingerprint, Hello hello, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(TimeSpan.FromSeconds(10));
        var (socket, tls) = await FirstAsync(hosts, port, fingerprint, patience.Token, ct);
        var client = new RemoteClient(socket, new(tls, RemoteJson.Default.ToPhone, RemoteJson.Default.ToComputer));
        try
        {
            await client._stream.WriteAsync(hello, patience.Token);
            return await client._stream.ReadAsync(Limit, patience.Token) switch
            {
                Welcome w => (client, w),
                Refused r => throw new RefusedException(r.Reason),
                _ => throw new UnreachableException("The computer ended the connection."),
            };
        }
        catch (Exception e)
        {
            await client.DisposeAsync();
            if (e is OperationCanceledException && !ct.IsCancellationRequested || e is IOException) throw new UnreachableException("The computer stopped answering.", e);
            throw;
        }
    }

    /// <summary>Tries all addresses at once and keeps the first that is really the computer. The phone has told nobody anything until then.</summary>
    private static async Task<(Socket, SslStream)> FirstAsync(IReadOnlyList<string> hosts, int port, string fingerprint, CancellationToken patience, CancellationToken ct)
    {
        using var won = CancellationTokenSource.CreateLinkedTokenSource(patience);
        var tries = hosts.Select(h => TryAsync(h, port, fingerprint, won.Token)).ToList();
        var open = tries.ToList();
        Exception? last = null;
        while (open.Count > 0)
        {
            var done = await Task.WhenAny(open);
            open.Remove(done);
            try
            {
                var result = await done;
                await won.CancelAsync();
                // Another one can have finished at the same moment.
                foreach (var t in open) _ = t.ContinueWith(x => x.Result.Item1.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                return result;
            }
            catch (Exception e) when (e is SocketException or IOException or AuthenticationException or OperationCanceledException) { last = e; }
        }
        ct.ThrowIfCancellationRequested();
        throw new UnreachableException("The computer does not answer.", last);
    }

    private static async Task<(Socket, SslStream)> TryAsync(string host, int port, string fingerprint, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, port, ct);
            // The certificate is the computer's own, so its fingerprint counts and not who signed it.
            var tls = new SslStream(new NetworkStream(socket, true), false, (_, c, _, _) => c is not null && Secrets.Same(Secrets.Fingerprint(c.GetRawCertData()), fingerprint));
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "tausharp", EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, ct);
            return (socket, tls);
        }
        catch { socket.Dispose(); throw; }
    }

    public Task SendAsync(ToComputer message) => _stream.WriteAsync(message, _end.Token);

    /// <summary>Hands over messages in order until the connection ends. The end is never an exception.</summary>
    public async Task ListenAsync(Action<ToPhone> receive)
    {
        var pinging = PingAsync();
        try
        {
            while (true)
            {
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(_end.Token);
                silence.CancelAfter(Protocol.Silence);
                if (await _stream.ReadAsync(Limit, silence.Token) is not { } m) return;
                if (m is not Pong) receive(m);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or ProtocolException) { }
        finally { await DisposeAsync(); await pinging; }
    }

    private async Task PingAsync()
    {
        try { while (true) { await Task.Delay(Protocol.PingEvery, _end.Token); await SendAsync(new Ping()); } }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    public ValueTask DisposeAsync()
    {
        _end.Cancel();
        // Closing the socket first keeps a dead connection from holding up the goodbye.
        _socket.Dispose();
        return ValueTask.CompletedTask;
    }
}
