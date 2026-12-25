using System.Globalization;

namespace TauSharp.Extensions.BuiltIn.Codemode;

/// <summary>
/// Limits how many scripts run at once in this process, across all sessions. Scripts wait in arrival order. The limit is 2, or
/// <c>TAUSHARP_CODEMODE_MAX_WORKERS</c>, and is read for every script.
/// </summary>
static class WorkerSlots
{
    static readonly Lock Gate = new();
    static readonly LinkedList<TaskCompletionSource<bool>> Waiting = [];
    static int _active;

    public static int Max => int.TryParse(Environment.GetEnvironmentVariable("TAUSHARP_CODEMODE_MAX_WORKERS"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 2;

    /// <summary>True when a slot was reserved, false when <paramref name="timeout"/> passed. Throws when cancelled.</summary>
    public static async Task<bool> ReserveAsync(TimeSpan timeout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Gate) { Waiting.AddLast(waiter); Admit(); }
        using var limit = new CancellationTokenSource(timeout);
        // Whoever completes the waiter first decides, so a slot cannot be granted to a script that gave up.
        await using var a = limit.Token.Register(() => waiter.TrySetResult(false));
        await using var b = ct.Register(() => waiter.TrySetCanceled(ct));
        try { return await waiter.Task.ConfigureAwait(false); }
        finally { lock (Gate) Waiting.Remove(waiter); }
    }

    public static void Release() { lock (Gate) { _active--; Admit(); } }

    static void Admit()
    {
        while (_active < Max && Waiting.First is { } next)
        {
            Waiting.RemoveFirst();
            if (next.Value.TrySetResult(true)) _active++;
        }
    }
}
