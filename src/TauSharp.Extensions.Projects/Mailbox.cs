using TauSharp.Extensibility;
using TauSharp.Projects;

namespace TauSharp.Extensions.Projects;

/// <summary>Takes the mail of one session that coordinates no project, while the session is open.</summary>
internal sealed class Mailbox(ConversationDirectory conversations, ISessionView session, Action<Mail> deliver) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly string _id = session.SessionId;
    private ProjectHostLock? _listening;
    private Timer? _timer;
    private bool _closed;

    public ConversationDirectory Conversations => conversations;
    public ConversationInfo? Self => conversations.Read(_id);

    /// <summary>Makes the conversation known to others. One that is only in memory stays unknown, because nobody could return to it.</summary>
    public void Introduce(string title, string directory)
    {
        if (session.SessionFile is not { } file) return;
        conversations.Save(_id, title, file, directory);
        Listen();
    }

    /// <summary>Starts taking mail, unless the conversation is unknown or open in another process.</summary>
    public void Listen()
    {
        lock (_lock)
        {
            if (_closed || _listening is not null || (_listening = conversations.TryListen(_id)) is null) return;
            _timer = new(_ => Check(), null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        }
    }

    private void Check()
    {
        // A check that takes long, or that runs while the session closes, is skipped.
        if (!_lock.TryEnter()) return;
        try
        {
            if (_listening is null) return;
            foreach (var (file, mail) in conversations.ReadMail(_id))
            {
                conversations.UpdateContacts(_id, c => c.Received(mail.From, mail.Hops));
                deliver(mail);
                // Only now, so that a message that could not be delivered is tried again.
                File.Delete(file);
            }
        }
        // For example, no model is chosen yet. The mail stays for the next check.
        catch (Exception) { }
        finally { _lock.Exit(); }
    }

    /// <summary>Stops taking mail and removes the conversation from what others see.</summary>
    public void Forget()
    {
        Stop();
        try { conversations.Remove(_id); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* It then stays listed, and nothing else is lost. */ }
    }

    private void Stop()
    {
        lock (_lock)
        {
            _timer?.Dispose();
            _listening?.Dispose();
            (_timer, _listening) = (null, null);
        }
    }

    public void Dispose() { lock (_lock) _closed = true; Stop(); }
}
