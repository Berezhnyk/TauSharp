# Computer use

The agent can look at your screen and use your mouse and keyboard, for work that has no command or file to do it with. It is off until you allow it, and each new conversation starts with it off.

Just ask for it, for example "Use computer use to draw a puppy in Paint". The agent then asks you for permission: for this conversation, always, or only to see the screen. After a no it does not ask again in that conversation.

Threads of a [project](projects.md) may do what its conversation may do. Turning it off there stops them too. If it is off, a thread asks, and the question appears on the thread.

You can also type `/computer` and choose how much you allow:

| | |
|---|---|
| `/computer control` | See the screen, use mouse and keyboard |
| `/computer look` | Only see the screen |
| `/computer off` | |
| `/computer model` | Choose the model that reads the screen |
| `/computer test` | Check whether that model finds things in a picture |

`--computer control` or `--computer look` does the same for one run from the shell.

**Ctrl+Alt+Esc stops the agent from any window** while it uses the mouse and keyboard. If another program already uses that combination, TauSharp says so, and you can only stop the agent in its own window.

## What you see while it works

On Windows, a yellow frame surrounds what the agent is looking at: the whole screen, or one window when it only needs that one. While it uses the mouse and keyboard, the frame is around the window that it uses. The frame follows the window. A label at its top says whether the agent is only looking or also using the mouse and keyboard. While it uses the mouse, the pointer has a yellow ring, which gets smaller and fills when the agent clicks, and glides to its target so that you can follow it.

The frame, label and ring are not in the screenshots that the model gets, and clicks go through them. On Windows versions before 10 2004 they disappear for a moment during each screenshot. They go away when the agent has finished its answer. Set `highlight` to `false` to do without them.

## Many steps at once

The agent can put many steps into one call: open a program, click, type, press keys, and draw lines or soft curves along a list of points. On Windows the answer says which controls have changed, such as the selected tool or the value of a slider, and sliders can be set to an exact number. The agent can also look at the result in the same call. That is much faster than one step at a time, because each call waits for the model.

## Skill for Paint

On Windows, TauSharp brings the [skill](resources.md#skills) `ms-paint`. The agent reads it before it draws in Paint. It knows, for example, which of the two colors fills a shape, and that a shape must be finished before the next one. To change it, copy the folder `skills/computer-use/ms-paint` from the program's folder to `~/.tausharp/agent/skills/`: a skill of yours with the same name is used instead.

## The model that reads the screen

The model of the conversation does not have to see the screen itself. Choose a vision model with `/computer model`, for example one on your own computer in [LM Studio or Ollama](local-models.md). It then gets each screenshot with a question and answers in words, with the positions of buttons and fields. The model of the conversation gets only this text and decides what to do.

- Screenshots go only to the model you chose. If it is not available, the agent gets an error; nothing is sent to another model instead.
- What the vision model writes about the screen does go to the model of the conversation. If that one runs in the cloud, so does the text that was read from your screen.
- Without a choice, the model of the conversation gets the screenshots, if it takes pictures.

On Windows the agent also gets the buttons, fields, menus and texts of the active window from the system, through the interface for screen readers: their names, exact places, which one is selected, and what a field contains. Of large areas without controls, such as the canvas of a drawing program, it gets the edges. That takes no vision model. Contents of password fields are left out. The rest goes to the model of the conversation, like everything that is read from the screen. Programs that do not tell the system about their controls, such as many games, leave only the picture.

Large pictures cost a local model a lot of time, so it gets as little as it needs:

1. First a small version of the picture, with the question which part matters.
2. Then only that part, sharper, to read the text or find the exact position of a button.

If the small version is not enough to find something, the model gets the large picture. The agent can also look at a single window, which leaves out everything else on the screen. `overviewSize` sets the size of the small version; `0` always sends the whole picture at `imageSize`.

TauSharp measures where the time goes. With a fast graphics card, or a model that thinks before every answer, writing takes longer than looking. Then the model gets one larger picture instead of two small ones, up to one and a half times `imageSize`. If a local model writes fewer than 20 tokens per second, TauSharp shows a warning. The model then probably does not run entirely on the graphics card: check its GPU offload and context length in LM Studio, and whether another loaded model takes up the memory.

A vision model that does not think, such as Qwen3-VL Instruct, answers fastest.

To click, a model must know where things are, and many vision models only describe. After you choose one, TauSharp shows it a test picture and tells you whether it finds things. The Qwen VL models are trained for this. The test also finds out how the model counts positions, which differs between models.

## Settings

They are in `~/.tausharp/agent/computer-use.json`. A project cannot change them.

```json
{
  "mode": "off",
  "visionModel": "lm-studio/qwen3-vl-8b",
  "coordinates": "normalized",
  "imageSize": 1600,
  "overviewSize": 1024,
  "highlight": true
}
```

| Setting | Default | Meaning |
|---|---|---|
| `mode` | `"off"` | Mode of new conversations: `off` (the agent asks first), `look` or `control`. Subagents and `--print` always start with it off. |
| `visionModel` | the model of the conversation | `provider/model` |
| `coordinates` | `"auto"` | How the vision model counts positions: `normalized` (0 to 1000), `normalizedYx` (the same with y first) or `pixels`. The test sets it. |
| `imageSize` | `1600` | Longest side of the pictures in pixels. Smaller is faster, larger is better for small text. |
| `overviewSize` | `1024` | Longest side of the small version that the model gets first. `0` turns this off. |
| `highlight` | `true` | Show the frame, the label and the ring around the pointer |
| `thinkingLevel` | `"off"` | Thinking of the vision model |
| `maxTokens` | `4096` | Limit for one answer of the vision model |

## Safety

The agent acts with your rights in every program that is open, without asking before each click. A page or mail on the screen can contain text that tries to mislead it. It is told to ignore such instructions and to ask before it sends, buys or deletes something, but models make mistakes. Stay at the computer while it works, and close what it should not touch. See [Security](security.md).

## Limits

- Windows 10 and later, and Linux with X11. Not macOS and not Wayland.
- Windows does not let TauSharp click in windows of programs that run as administrator, on the lock screen, or in the prompts of User Account Control.
- Only one conversation at a time can use the mouse and keyboard.
- On Linux, several monitors count as one display, the agent knows the screen only from pictures, there is no frame or ring, and the agent cannot choose a single window or bring it to the front.
