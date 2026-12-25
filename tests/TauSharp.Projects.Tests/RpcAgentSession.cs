using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TauSharp.Projects.Tests;

public sealed record RpcOptions
{
    /// <summary>The harness command line that comes before <c>--mode rpc</c>.</summary>
    public required IReadOnlyList<string> Command { get; init; }
    public IReadOnlyList<string> ExtraArguments { get; init; } = [];
    public TimeSpan CommandTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan ExitTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

/// <summary>Runs threads on the real pi over its RPC protocol, to test the host against live agent processes.</summary>
public sealed class RpcAgentSessionFactory(RpcOptions options) : IAgentSessionFactory
{
    public async Task<IAgentSession> StartAsync(AgentSessionRequest request, Action<AgentEvent> onEvent, CancellationToken ct = default)
    {
        Directory.CreateDirectory(request.SessionDirectory);
        // The prompt goes through a file: Windows limits a command line to 32,767 characters.
        var promptFile = Path.Combine(request.SessionDirectory, "system-prompt.md");
        ProjectStore.WriteAtomic(promptFile, request.SystemPrompt);

        var start = new ProcessStartInfo(options.Command[0])
        {
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            UseShellExecute = false,
        };
        foreach (var a in options.Command.Skip(1)) start.ArgumentList.Add(a);
        void Arg(params ReadOnlySpan<string> args) { foreach (var a in args) start.ArgumentList.Add(a); }
        Arg("--mode", "rpc", "--session-dir", request.SessionDirectory, "--append-system-prompt", promptFile);
        if (request.SessionFile is { } file && File.Exists(file)) Arg("--session", file);
        if (request.Model is { } model) Arg("--model", model);
        if (request.Thinking is { } thinking) Arg("--thinking", thinking);
        foreach (var a in options.ExtraArguments) Arg(a);

        Process process;
        try { process = Process.Start(start)!; }
        catch (Exception e) { throw new ProjectException($"The thread's agent could not start: {e.Message}"); }
        var session = new RpcAgentSession(process, options, onEvent);
        try
        {
            // Proves that the process is up and speaks the protocol before the thread counts as running.
            await session.SendAsync(new JsonObject { ["type"] = "get_state" }, ct);
            await session.SendAsync(new JsonObject { ["type"] = "set_session_name", ["name"] = request.Title }, ct);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }
}

public sealed class RpcAgentSession : IAgentSession
{
    private readonly Process _process;
    private readonly RpcOptions _options;
    private readonly Action<AgentEvent> _onEvent;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> _waiting = new();
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly StringBuilder _stderr = new();
    private readonly Task _reader, _errors;
    private int _nextId;
    private volatile bool _disposed;
    private string? _lastText, _lastError;

    internal RpcAgentSession(Process process, RpcOptions options, Action<AgentEvent> onEvent)
    {
        (_process, _options, _onEvent) = (process, options, onEvent);
        _errors = Task.Run(ReadErrorsAsync);
        _reader = Task.Run(ReadAsync);
    }

    public async Task PromptAsync(string text, CancellationToken ct = default)
    {
        // With a streaming behavior set, pi starts a run when idle and steers when busy, without a race.
        var data = await SendAsync(new JsonObject { ["type"] = "prompt", ["message"] = text, ["streamingBehavior"] = "steer" }, ct);
        if ((string?)data?["disposition"] == "handled") _onEvent(new AgentEvent.Settled(null, false, null));
    }

    public async Task AbortAsync(CancellationToken ct = default)
    {
        await SendAsync(new JsonObject { ["type"] = "clear_queue" }, ct);
        await SendAsync(new JsonObject { ["type"] = "abort" }, ct);
    }

    public Task AnswerAsync(string requestId, string method, string? answer, CancellationToken ct = default)
    {
        var response = new JsonObject { ["type"] = "extension_ui_response", ["id"] = requestId };
        if (answer is null) response["cancelled"] = true;
        else if (method == "confirm") response["confirmed"] = answer.Equals("yes", StringComparison.OrdinalIgnoreCase);
        else response["value"] = answer;
        return WriteAsync(response, ct);
    }

    public async Task<AgentStats?> GetStatsAsync(CancellationToken ct = default)
    {
        var data = await SendAsync(new JsonObject { ["type"] = "get_session_stats" }, ct);
        if (data is null) return null;
        long T(string name) => (long?)data["tokens"]?[name] ?? 0;
        return new((string?)data["sessionFile"], new(T("input"), T("output"), T("cacheRead"), T("cacheWrite"), (decimal?)(double?)data["cost"] ?? 0));
    }

    internal async Task<JsonNode?> SendAsync(JsonObject command, CancellationToken ct)
    {
        var id = $"p{Interlocked.Increment(ref _nextId)}";
        command["id"] = id;
        var done = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[id] = done;
        try
        {
            if (_reader.IsCompleted) throw Gone();
            await WriteAsync(command, ct);
            return await done.Task.WaitAsync(_options.CommandTimeout, ct);
        }
        catch (TimeoutException)
        {
            throw new ProjectException($"The thread's agent did not answer \"{command["type"]}\" in time.");
        }
        finally { _waiting.TryRemove(id, out _); }
    }

    private async Task WriteAsync(JsonObject record, CancellationToken ct)
    {
        await _write.WaitAsync(ct);
        try
        {
            // Not cancelled midway: half a line would break the protocol for good.
            await _process.StandardInput.WriteAsync(record.ToJsonString(Json.Line) + "\n");
            await _process.StandardInput.FlushAsync(CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { throw Gone(); }
        finally { _write.Release(); }
    }

    private async Task ReadAsync()
    {
        try
        {
            // StreamReader.ReadLine splits on CR, LF and CRLF only, and JSON escapes CR inside strings,
            // so U+2028 and U+2029 stay inside their record as the protocol requires.
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (line.Length == 0) continue;
                JsonNode? node;
                try { node = JsonNode.Parse(line); }
                catch (JsonException) { continue; }
                try { Handle(node); }
                catch (Exception e) when (e is InvalidOperationException or FormatException) { } // An unexpected shape.
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }

        await Task.WhenAny(_errors, Task.Delay(1000));
        foreach (var w in _waiting.Values) w.TrySetException(Gone());
        if (!_disposed) _onEvent(new AgentEvent.Exited(Gone().Message));
    }

    private void Handle(JsonNode? r)
    {
        switch ((string?)r?["type"])
        {
            case "response":
                if ((string?)r["id"] is not { } id || !_waiting.TryGetValue(id, out var done)) break;
                if ((bool?)r["success"] == true) done.TrySetResult(r["data"]);
                else done.TrySetException(new ProjectException((string?)r["error"] ?? "The thread's agent refused the command."));
                break;
            case "agent_start":
                (_lastText, _lastError) = (null, null);
                _onEvent(new AgentEvent.Started());
                break;
            case "message_end" when r!["message"] is { } message && (string?)message["role"] == "assistant":
                var text = message["content"] switch
                {
                    JsonArray parts => string.Join("\n", parts.Where(p => (string?)p?["type"] == "text").Select(p => (string?)p!["text"])),
                    JsonValue v => (string?)v,
                    _ => null,
                };
                if (!string.IsNullOrWhiteSpace(text)) _lastText = text.Trim();
                _lastError = (string?)message["stopReason"] == "error" ? (string?)message["errorMessage"] ?? "The model request failed." : null;
                break;
            case "tool_execution_start":
                _onEvent(new AgentEvent.Activity(Describe(r)));
                break;
            case "agent_settled":
                _onEvent(new AgentEvent.Settled(_lastText, (bool?)r["aborted"] == true, _lastError));
                break;
            case "extension_ui_request" when (string?)r["method"] is "select" or "confirm" or "input" or "editor":
                var title = (string?)r["title"] ?? "";
                if ((string?)r["message"] is { Length: > 0 } body) title += "\n" + body;
                var method = (string)r["method"]!;
                IReadOnlyList<string> options = method == "confirm" ? ["yes", "no"]
                    : [.. (r["options"] as JsonArray ?? []).Select(o => o?.ToString() ?? "")];
                var timeout = (double?)r["timeout"] is { } ms ? TimeSpan.FromMilliseconds(ms) : (TimeSpan?)null;
                _onEvent(new AgentEvent.Asked((string)r["id"]!, method, title, options, timeout));
                break;
        }
    }

    private static string Describe(JsonNode r)
    {
        var args = r["args"] as JsonObject;
        var detail = args?["command"] ?? args?["path"] ?? args?["file_path"] ?? args?["pattern"] ?? args?["query"];
        return Text.OneLine($"{(string?)r["toolName"]} {detail}", 120);
    }

    private async Task ReadErrorsAsync()
    {
        try
        {
            while (await _process.StandardError.ReadLineAsync() is { } line)
                lock (_stderr)
                {
                    _stderr.AppendLine(line);
                    if (_stderr.Length > 8000) _stderr.Remove(0, _stderr.Length - 4000);
                }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    private ProjectException Gone()
    {
        string tail;
        lock (_stderr) tail = _stderr.ToString().Trim();
        if (tail.Length > 1000) tail = tail[^1000..];
        return new("The thread's agent stopped running." + (tail.Length > 0 ? $"\n{tail}" : ""));
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        // Closing stdin asks for an orderly shutdown, which saves the session.
        try { _process.StandardInput.Close(); } catch (Exception e) when (e is IOException or InvalidOperationException) { }
        using var timeout = new CancellationTokenSource(_options.ExitTimeout);
        try { await _process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
        }
        await Task.WhenAny(_reader, Task.Delay(2000));
        _process.Dispose();
    }
}
