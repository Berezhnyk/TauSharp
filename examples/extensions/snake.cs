/// <summary><c>/snake</c>: a game in place of the editor. Shows components with their own keys, timer and drawing.</summary>
public class Snake : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterCommand("snake", new() { Description = "Play while the agent works", Handler = async (_, ctx) =>
        {
            Game? game = null;
            var score = await ctx.UI.CustomAsync<string>((theme, done) => game = new(theme, done, ctx.UI.RequestRender));
            game?.Dispose();
            if (score is not null) ctx.UI.Notify(score);
        } });
        return Task.CompletedTask;
    }

    sealed class Game : IFocusable, IDisposable
    {
        const int Columns = 30, Rows = 12;
        readonly ITheme _theme; readonly Action<string?> _done; readonly Action _render; readonly Timer _timer; readonly Lock _lock = new();
        readonly LinkedList<(int X, int Y)> _snake = new([(5, 6), (4, 6), (3, 6)]);
        (int X, int Y) _direction = (1, 0), _food = (20, 6);

        public Game(ITheme theme, Action<string?> done, Action render) { (_theme, _done, _render) = (theme, done, render); _timer = new(_ => Step(), null, 150, 150); }
        public bool Focused { get; set; }
        public void Dispose() => _timer.Dispose();

        void Step()
        {
            lock (_lock)
            {
                var head = _snake.First!.Value; var next = (X: head.X + _direction.X, Y: head.Y + _direction.Y);
                if (next.X < 0 || next.Y < 0 || next.X >= Columns || next.Y >= Rows || _snake.Contains(next)) { _timer.Change(-1, -1); _done($"Game over. You got {_snake.Count - 3} points."); return; }
                _snake.AddFirst(next);
                if (next != _food) _snake.RemoveLast(); else do _food = (Random.Shared.Next(Columns), Random.Shared.Next(Rows)); while (_snake.Contains(_food));
            }
            _render();
        }

        public bool HandleKey(KeyEvent key)
        {
            if (key.Key is "escape" or "ctrl+c") { _done(null); return true; }
            var d = key.Key switch { "up" => (0, -1), "down" => (0, 1), "left" => (-1, 0), "right" => (1, 0), _ => _direction };
            lock (_lock) if (d != (-_direction.X, -_direction.Y)) _direction = d;
            return true;
        }

        public IReadOnlyList<string> Render(int width)
        {
            if (width < Columns * 2 + 2) return [_theme.Fg("warning", "The terminal is too narrow")];
            lock (_lock)
            {
                var edge = _theme.Fg("border", new string('─', Columns * 2 + 2));
                return [edge, .. Enumerable.Range(0, Rows).Select(y => " " + string.Concat(Enumerable.Range(0, Columns).Select(x => _snake.Contains((x, y)) ? _theme.Fg("success", "██") : (x, y) == _food ? _theme.Fg("error", "●") + " " : "  "))), edge, _theme.Fg("dim", $" {_snake.Count - 3} points, escape to leave")];
            }
        }
    }
}
