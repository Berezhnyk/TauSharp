using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;

namespace TauSharp.Remote;

/// <summary>A phone that may connect.</summary>
/// <param name="KeyHash">Only the hash is kept, so the file does not let anyone in.</param>
public sealed record KnownPhone(string Id, string Name, string KeyHash, DateTimeOffset AddedAt, DateTimeOffset SeenAt);

/// <summary>What the computer keeps about phones.</summary>
/// <param name="Certificate">PKCS #12 with the private key.</param>
public sealed record PhoneFile(bool IsOn, int Port, byte[]? Certificate, IReadOnlyList<KnownPhone> Phones)
{
    public static PhoneFile Empty { get; } = new(false, Protocol.DefaultPort, null, []);
}

/// <summary>One connected phone, seen from the computer.</summary>
public interface IPhone
{
    string Id { get; }
    /// <summary>Queues a message. It never waits.</summary>
    void Send(ToPhone message);
}

/// <summary>What answers a connected phone. Its methods are called one after the other, on any thread.</summary>
public interface IPhoneSession : IAsyncDisposable
{
    Task ReceiveAsync(ToComputer message);
}

/// <summary>
/// Lets paired phones in. Every connection is encrypted with the computer's own certificate, whose fingerprint the phone got from the QR
/// code. A phone shows a key that this computer gave it, or a code that works once. Addresses outside private networks are turned away.
/// </summary>
/// <param name="save">Called with each change of what must be kept.</param>
public sealed class RemoteServer(PhoneFile file, Action<PhoneFile> save, string computer, string app, Func<IPhone, IPhoneSession> connect, Action<string, Exception>? log = null) : IAsyncDisposable
{
    /// <summary>A code on the screen must not work for someone who sees it later.</summary>
    public static readonly TimeSpan CodeLasts = TimeSpan.FromMinutes(5);
    private const int StrangerLimit = 4096, PhoneLimit = 1_000_000, MaxStrangers = 16;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Connected> _connected = [];
    private readonly CancellationTokenSource _stop = new();
    private (string Code, DateTimeOffset Until)? _code;
    private TcpListener? _listener;
    private X509Certificate2? _certificate;
    private Task _accepting = Task.CompletedTask;
    private int _strangers;

    public PhoneFile File { get; private set; } = file;
    public int Port { get; private set; }
    public TimeProvider Time { get; init; } = TimeProvider.System;
    /// <summary>The list of phones, or which of them are connected, changed. Raised on any thread.</summary>
    public event Action? Changed;
    /// <summary>A phone used the code.</summary>
    public event Action<KnownPhone>? Paired;
    public bool IsConnected(string phone) { lock (_lock) return _connected.ContainsKey(phone); }

    /// <summary>
    /// Starts to listen. When the usual port is in use, another one is taken and kept, as long as no phone knows the first one.
    /// Later that is an error, which mostly means that TauSharp runs twice.
    /// </summary>
    public void Start()
    {
        if (File.Certificate is not { } saved) Keep(File with { Certificate = saved = NewCertificate() });
        // Windows cannot use a key that only exists in memory for TLS, and loading it from PKCS #12 gives it a place.
        _certificate = X509CertificateLoader.LoadPkcs12(saved, null);
        _listener = Listen(File.Port, File.Phones.Count == 0);
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        if (Port != File.Port) Keep(File with { Port = Port });
        _accepting = Task.Run(AcceptAsync);
    }

    private static TcpListener Listen(int port, bool mayMove)
    {
        TcpListener New(int p) { var l = Socket.OSSupportsIPv6 ? TcpListener.Create(p) : new TcpListener(IPAddress.Any, p); l.Start(); return l; }
        try { return New(port); }
        catch (SocketException e) when (mayMove && e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied) { return New(0); }
    }

    private static byte[] NewCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=TauSharp", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var c = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddYears(30));
        return c.Export(X509ContentType.Pkcs12);
    }

    /// <summary>A new link for one phone. An earlier one stops working.</summary>
    public PairingLink NewLink(IReadOnlyList<string> hosts)
    {
        var code = Secrets.NewCode();
        lock (_lock) _code = (code, Time.GetUtcNow() + CodeLasts);
        return new(computer, hosts, Port, Secrets.Fingerprint(_certificate!.RawData), code);
    }

    public void CancelLink() { lock (_lock) _code = null; }

    /// <summary>Forgets a phone and ends its connection.</summary>
    public void Remove(string phone)
    {
        Connected? open;
        lock (_lock)
        {
            Keep(File with { Phones = [.. File.Phones.Where(p => p.Id != phone)] });
            _connected.Remove(phone, out open);
        }
        open?.End();
        Changed?.Invoke();
    }

    private void Keep(PhoneFile next) { File = next; save(next); }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            Socket socket;
            try { socket = await _listener!.AcceptSocketAsync(_stop.Token); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException e) { log?.Invoke("Waiting for a phone", e); await Task.Delay(500); continue; }
            if (socket.RemoteEndPoint is not IPEndPoint from || !Network.IsNear(from.Address) || Volatile.Read(ref _strangers) >= MaxStrangers) { socket.Dispose(); continue; }
            _ = ServeAsync(socket);
        }
    }

    private async Task ServeAsync(Socket socket)
    {
        Interlocked.Increment(ref _strangers);
        var isStranger = true;
        void Known() { if (isStranger) { isStranger = false; Interlocked.Decrement(ref _strangers); } }
        try
        {
            socket.NoDelay = true;
            await using var tls = new SslStream(new NetworkStream(socket, true));
            using var patience = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            patience.CancelAfter(TimeSpan.FromSeconds(15));
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }, patience.Token);
            var stream = new MessageStream<ToComputer, ToPhone>(tls, RemoteJson.Default.ToComputer, RemoteJson.Default.ToPhone);
            if (await stream.ReadAsync(StrangerLimit, patience.Token) is not Hello hello) return;
            var (phone, answer) = Check(hello);
            await stream.WriteAsync(answer, patience.Token);
            if (phone is null) return;
            Known();
            await TalkAsync(phone, stream);
        }
        catch (Exception e) when (e is IOException or AuthenticationException or OperationCanceledException or ProtocolException or ObjectDisposedException or SocketException) { /* The phone left, or it was none. */ }
        catch (Exception e) { log?.Invoke("Serving a phone", e); }
        finally { Known(); socket.Dispose(); }
    }

    private (KnownPhone? Phone, ToPhone Answer) Check(Hello hello)
    {
        if (hello.Version != Protocol.Version) return (null, new Refused(hello.Version < Protocol.Version ? RefusalReason.OldPhone : RefusalReason.OldComputer));
        KnownPhone? added = null;
        try
        {
            lock (_lock)
            {
                var now = Time.GetUtcNow();
                if (hello.Code is { } code)
                {
                    if (_code is not { } open || now > open.Until || !Secrets.Same(open.Code, code)) return (null, new Refused(RefusalReason.CodeExpired));
                    _code = null;
                    var key = Secrets.NewKey();
                    var name = new string([.. hello.Name.Where(c => !char.IsControl(c)).Take(40)]).Trim();
                    added = new(Guid.NewGuid().ToString("N"), name.Length > 0 ? name : "Phone", Secrets.Hash(key), now, now);
                    Keep(File with { Phones = [.. File.Phones, added] });
                    // The phone learns its id together with the key.
                    return (added, new Welcome(Protocol.Version, computer, app, Network.Hosts(), added.Id + "." + key));
                }
                if (hello.Key is not { } given || File.Phones.FirstOrDefault(p => p.Id == hello.Phone) is not { } known || !Secrets.Same(known.KeyHash, Secrets.Hash(given))) return (null, new Refused(RefusalReason.Removed));
                known = known with { SeenAt = now };
                Keep(File with { Phones = [.. File.Phones.Select(p => p.Id == known.Id ? known : p)] });
                return (known, new Welcome(Protocol.Version, computer, app, Network.Hosts()));
            }
        }
        finally { if (added is not null) Paired?.Invoke(added); }
    }

    private async Task TalkAsync(KnownPhone phone, MessageStream<ToComputer, ToPhone> stream)
    {
        using var end = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        var me = new Connected(phone.Id, end);
        Connected? earlier;
        lock (_lock)
        {
            // It could have been removed since its key was checked.
            if (File.Phones.All(p => p.Id != phone.Id)) return;
            // A phone that lost its connection comes back before the computer has noticed.
            earlier = _connected.GetValueOrDefault(phone.Id);
            _connected[phone.Id] = me;
        }
        earlier?.End();
        Changed?.Invoke();
        var sending = SendAsync(me, stream, end.Token);
        try
        {
            await using var session = connect(me);
            while (true)
            {
                using var silence = CancellationTokenSource.CreateLinkedTokenSource(end.Token);
                silence.CancelAfter(Protocol.Silence);
                if (await stream.ReadAsync(PhoneLimit, silence.Token) is not { } message) return;
                if (message is Ping) me.Send(new Pong());
                else if (message is not Hello) await session.ReceiveAsync(message);
            }
        }
        finally
        {
            me.End();
            lock (_lock) if (_connected.GetValueOrDefault(phone.Id) == me) _connected.Remove(phone.Id);
            Changed?.Invoke();
            await sending;
        }
    }

    private static async Task SendAsync(Connected phone, MessageStream<ToComputer, ToPhone> stream, CancellationToken ct)
    {
        try { await foreach (var m in phone.Outgoing.ReadAllAsync(ct)) await stream.WriteAsync(m, ct); }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { phone.End(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener?.Dispose();
        await _accepting;
        _certificate?.Dispose();
    }

    private sealed class Connected(string id, CancellationTokenSource end) : IPhone
    {
        private readonly Channel<ToPhone> _outgoing = Channel.CreateUnbounded<ToPhone>();
        public string Id => id;
        public ChannelReader<ToPhone> Outgoing => _outgoing.Reader;
        public void Send(ToPhone message) => _outgoing.Writer.TryWrite(message);
        public void End() { try { end.Cancel(); } catch (ObjectDisposedException) { /* It ended by itself. */ } }
    }
}
