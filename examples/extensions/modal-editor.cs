/// <summary>A prompt editor with a normal and an insert mode, as in vi. Only the most common keys.</summary>
public class ModalEditor : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.On<SessionStartEvent>((_, ctx) => { if (ctx.UI.Terminal is { } t) t.EditorFactory = c => new Vi(c); return Task.CompletedTask; });
        return Task.CompletedTask;
    }

    sealed class Vi(PromptEditorContext context) : PromptEditor(context)
    {
        bool _normal;

        public override bool HandleKey(KeyEvent key)
        {
            // Escape in normal mode still stops the agent.
            if (key.Key == "escape" && !_normal && !IsShowingAutocomplete) { Mode(true); return true; }
            if (!_normal || key.Text is not { Length: 1 } text || key.IsPaste) return base.HandleKey(key);
            switch (text[0])
            {
                case 'i': Mode(false); break;
                case 'a': Press("right"); Mode(false); break;
                case 'A': Press("end"); Mode(false); break;
                case 'I': Press("home"); Mode(false); break;
                case 'h': Press("left"); break;
                case 'l': Press("right"); break;
                case 'j': Press("down"); break;
                case 'k': Press("up"); break;
                case 'w': Press("alt+right"); break;
                case 'b': Press("alt+left"); break;
                case '0': Press("home"); break;
                case '$': Press("end"); break;
                case 'x': Press("delete"); break;
                case 'D': Press("ctrl+k"); break;
                case 'u': Press("ctrl+-"); break;
            }
            return true;
        }
        void Press(string key) => base.HandleKey(new(key));
        void Mode(bool normal) { _normal = normal; context.Tui.RequestRender(); }

        protected override string RenderBottomBorder(int width, int hiddenRows)
        {
            var label = _normal ? " NORMAL " : " INSERT ";
            return width < label.Length + 4 ? base.RenderBottomBorder(width, hiddenRows) : BorderColor(new string('─', width - label.Length - 2) + label + "──");
        }
    }
}
