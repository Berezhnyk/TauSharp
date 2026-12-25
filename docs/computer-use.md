# Computer use

The agent can look at your screen and use your mouse and keyboard, for work that has no command or file to do it with. It is off until you turn it on, and each new conversation starts with it off.

Type `/computer` and choose how much you allow:

| | |
|---|---|
| `/computer control` | See the screen, use mouse and keyboard |
| `/computer look` | Only see the screen |
| `/computer off` | |
| `/computer model` | Choose the model that reads the screen |
| `/computer test` | Check whether that model finds things in a picture |

`--computer control` or `--computer look` does the same for one run from the shell.

**Ctrl+Alt+Esc stops the agent from any window** while it uses the mouse and keyboard. If another program already uses that combination, TauSharp says so, and you can only stop the agent in its own window.

## The model that reads the screen

The model of the conversation does not have to see the screen itself. Choose a vision model with `/computer model`, for example one on your own computer in [LM Studio or Ollama](local-models.md). It then gets each screenshot with a question and answers in words, with the positions of buttons and fields. The model of the conversation gets only this text and decides what to do.

- Screenshots go only to the model you chose. If it is not available, the agent gets an error; nothing is sent to another model instead.
- What the vision model writes about the screen does go to the model of the conversation. If that one runs in the cloud, so does the text that was read from your screen.
- Without a choice, the model of the conversation gets the screenshots, if it takes pictures.

To click, a model must know where things are, and many vision models only describe. After you choose one, TauSharp shows it a test picture and tells you whether it finds things. The Qwen VL models are trained for this. The test also finds out how the model counts positions, which differs between models.

## Settings

They are in `~/.tausharp/agent/computer-use.json`. A project cannot change them.

```json
{
  "mode": "off",
  "visionModel": "lm-studio/qwen3-vl-8b",
  "coordinates": "normalized",
  "imageSize": 1600
}
```

| Setting | Default | Meaning |
|---|---|---|
| `mode` | `"off"` | Mode of new conversations: `off`, `look` or `control`. Project threads, subagents and `--print` always start with it off. |
| `visionModel` | the model of the conversation | `provider/model` |
| `coordinates` | `"auto"` | How the vision model counts positions: `normalized` (0 to 1000), `normalizedYx` (the same with y first) or `pixels`. The test sets it. |
| `imageSize` | `1600` | Longest side of the pictures in pixels. Smaller is faster, larger is better for small text. |
| `thinkingLevel` | `"off"` | Thinking of the vision model |
| `maxTokens` | `4096` | Limit for one answer of the vision model |

## Safety

The agent acts with your rights in every program that is open, without asking before each click. A page or mail on the screen can contain text that tries to mislead it. It is told to ignore such instructions and to ask before it sends, buys or deletes something, but models make mistakes. Stay at the computer while it works, and close what it should not touch. See [Security](security.md).

## Limits

- Windows 10 and later, and Linux with X11. Not macOS and not Wayland.
- Windows does not let TauSharp click in windows of programs that run as administrator, on the lock screen, or in the prompts of User Account Control.
- Only one conversation at a time can use the mouse and keyboard.
- On Linux, several monitors count as one display.
