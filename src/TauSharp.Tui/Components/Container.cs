namespace TauSharp.Tui;

/// <summary>Shows components below each other.</summary>
/// <remarks>Components may return the same list again while nothing changed. So neither side may modify a list after it was returned.</remarks>
public class Container : IMouseComponent
{
    private readonly List<IComponent> _children = [];

    public IReadOnlyList<IComponent> Children => _children;

    /// <summary>The children's output in the last frame.</summary>
    internal ChildLines? RenderedLines { get; private set; }

    /// <summary>Whether <see cref="Render"/> does nothing but join the children. Then a parent container can skip that step.</summary>
    internal bool JoinsChildrenOnly { get; }

    public Container() => JoinsChildrenOnly = GetType() == typeof(Container);

    public Container(params IEnumerable<IComponent> children) : this() => _children.AddRange(children);

    public virtual void AddChild(IComponent component) => _children.Add(component);
    public virtual void InsertChild(int index, IComponent component) => _children.Insert(index, component);
    public virtual void RemoveChild(IComponent component) => _children.Remove(component);
    public virtual void Clear() => _children.Clear();

    public virtual void Invalidate()
    {
        foreach (var child in _children) child.Invalidate();
    }

    public virtual IReadOnlyList<string> Render(int width) => RenderChildLines(width).Join();

    internal ChildLines RenderChildLines(int width) => RenderedLines = ChildLines.Render(_children, width, RenderedLines);

    public virtual MouseResult? HandleMouse(MouseEvent e)
    {
        if (e.Y < 0 || e.Y >= e.Height) return null;
        var lines = RenderedLines?.Width == e.Width ? RenderedLines : ChildLines.Render(_children, e.Width, null);
        return lines.DispatchMouse(e);
    }
}
