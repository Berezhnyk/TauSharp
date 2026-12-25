namespace TauSharp.Tui;

/// <summary>Snapshots to go back to. The oldest is dropped beyond <see cref="Limit"/>. States must be immutable.</summary>
public sealed class UndoStack<T> where T : class
{
    public const int Limit = 1000;
    private readonly LinkedList<T> _states = [];

    public int Count => _states.Count;

    public void Push(T state)
    {
        if (_states.Count >= Limit) _states.RemoveFirst();
        _states.AddLast(state);
    }

    public T? Pop()
    {
        var state = _states.Last?.Value;
        if (state is not null) _states.RemoveLast();
        return state;
    }

    public void Clear() => _states.Clear();
}
