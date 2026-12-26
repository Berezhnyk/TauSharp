using System.Buffers.Binary;
using System.Net.Security;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TauSharp.Remote;

/// <summary>One side sent something that this protocol does not have.</summary>
public sealed class ProtocolException(string message) : Exception(message);

public static class Protocol
{
    /// <summary>Goes up when an older app could no longer follow.</summary>
    public const int Version = 1;
    public const int DefaultPort = 47611;
    /// <summary>How often the phone says that it is still there.</summary>
    public static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(10);
    /// <summary>A side that heard nothing for this long gives the connection up.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);
}

/// <summary>Messages over one encrypted connection. Each is a length of 4 bytes and then JSON.</summary>
internal sealed class MessageStream<TIn, TOut>(SslStream stream, JsonTypeInfo<TIn> read, JsonTypeInfo<TOut> write) : IAsyncDisposable where TIn : class
{
    private readonly SemaphoreSlim _writing = new(1, 1);
    private readonly byte[] _head = new byte[4];

    /// <summary>The next message. Null at the end of the connection.</summary>
    public async Task<TIn?> ReadAsync(int limit, CancellationToken ct)
    {
        if (await stream.ReadAtLeastAsync(_head, 4, false, ct) < 4) return null;
        var length = BinaryPrimitives.ReadInt32BigEndian(_head);
        if (length <= 0 || length > limit) throw new ProtocolException($"A message of {length} bytes was not expected.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, ct);
        try { return JsonSerializer.Deserialize(body, read) ?? throw new ProtocolException("An empty message."); }
        catch (Exception e) when (e is JsonException or NotSupportedException) { throw new ProtocolException($"A message could not be read: {e.Message}"); }
    }

    public async Task WriteAsync(TOut message, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message, write);
        var all = new byte[json.Length + 4];
        BinaryPrimitives.WriteInt32BigEndian(all, json.Length);
        json.CopyTo(all, 4);
        await _writing.WaitAsync(ct);
        try { await stream.WriteAsync(all, ct); await stream.FlushAsync(ct); }
        finally { _writing.Release(); }
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}
