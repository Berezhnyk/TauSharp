namespace TauSharp.Tui;

/// <summary>
/// A piece of terminal UI. <see cref="Render"/> returns styled lines that must not be wider than <paramref name="width"/> cells.
/// </summary>
public interface IComponent
{
    IReadOnlyList<string> Render(int width);
    /// <summary>Drops cached lines, for example after a theme change.</summary>
    void Invalidate() { }
}

/// <summary>A component that can take keyboard focus.</summary>
public interface IFocusable : IComponent
{
    bool Focused { get; set; }
    /// <summary>Returns true when the key was used.</summary>
    bool HandleKey(KeyEvent key);
}
