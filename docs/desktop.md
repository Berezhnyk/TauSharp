# Desktop app

`tausharp-desktop` is a window on the same agent as the `tausharp` command. Both use the same sessions, settings, sign-ins and extensions, so you can start in one and continue in the other. The Windows installer, the Mac app and the release archives hold both programs. It runs on Windows, macOS and Linux.

```sh
tausharp-desktop path/to/folder
```

Without a folder, the app starts with your earlier sessions. From the source code, run `dotnet run --project src/TauSharp.Desktop`.

## Sessions

The sidebar lists sessions by folder. Several can be open and run at the same time. The yellow **Asks you** label marks a session that waits for an answer.

- While the agent works, **Enter** sends a message that reaches it before its next step, and **Alt+Enter** sends one for when it is done. **Take back** returns waiting messages to the message box.
- Answer a question with the arrow keys and Enter, or with the number of the choice. Type to filter a long list. While you write a message, the keyboard stays there: **Shift+Tab** goes to the question. Letters you type at a short question go to the message box.
- While the agent works, one line says what it does, how many tools it has called and how many threads it started. **More** on the right shows every thought and tool call where it happened, and **Less** hides them again. When the agent is done, the line moves to the top of its answer. To always see every step, turn off **Settings > Appearance > Noise-free conversations**. The output of a `!` command always shows.
- `/` lists commands, `@` lists files, and `!` runs a shell command yourself. Paste or drop images and files into the message box.
- Drag over the conversation to select text, also across several paragraphs and messages. Ctrl+C copies it, with list markers and table columns.
- Point at one of your messages and use its arrow button to edit it and try again, or to copy the conversation up to there into a new session.
- The side panel shows the files that the session changed, its context use, tokens and cost. The cost is what the provider reports, or an estimate from list prices where it reports none; the panel says which.
- Drag the inner edge of the sidebar or the side panel to make it wider or narrower. The app remembers both widths. Double-click the edge to go back to the automatic width. With the keyboard, move to the edge with Tab and use the arrow keys.

## Images, videos and documents

Images, videos and documents that an answer names, or that the agent made on the way to it, appear below the answer. Click one, or move to it with Tab and press Enter, and it opens in the app. So do links to files in an answer, pictures in your own messages, the files in the side panel, and pictures that a tool returned.

| Files | How they are shown |
|---|---|
| PNG, JPEG, GIF, WebP, BMP, SVG | Images. All but SVG can be zoomed, and GIFs move |
| MP4, WebM, MP3, WAV and others | With the usual controls. Which formats play depends on the system |
| PDF | All pages, with zoom |
| Word, PowerPoint | Text, tables and pictures without the exact layout |
| Excel, CSV | Tables. Formulas show their saved result |
| Markdown, web pages, text, code | As you would expect. Links in a web page open in your browser |

Left and Right go to the other files of the same answer, `+`, `-` and `0` zoom, and Esc goes back to the conversation. The buttons at the top right open the file in its own program or show its folder.

Videos, audio, SVG and web pages use the browser engine of the system. Windows 11 and macOS have one. Windows 10 may need Microsoft's [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/), and Linux needs WebKitGTK 4.1 (`libwebkit2gtk-4.1-0` on Ubuntu). Without it, everything else still opens. A web page runs its scripts, as in your browser.

## Conversations

A conversation under **Conversations** in the sidebar needs no folder and belongs to no project. Press **+** there or Ctrl+Shift+N. Ask it about anything, including your projects, or have it [pass something on](projects.md#across-projects) to them. Files that the agent creates there go to `conversations/files/` in the agent directory, which all these conversations share.

When a message arrives for a project or conversation that is closed, the app opens it in the background. **Asks you** marks it if it needs an answer from you.

## Projects

Open or create a [project](projects.md) in the sidebar. The conversation is with the coordinator. The side panel shows the threads, their questions to you, and the project's rules, memory, files and schedule. The line at the end of the conversation counts the threads that work now. **Usage** adds up the conversation and all threads.

Where a message mentions a thread, such as "Thread #8", the mention is a link that opens the thread in the side panel. The rows for starting, reading and writing to a thread have the same link.

Threads are grouped by state, so working, failed, interrupted, stopped and finished ones are easy to tell apart. Open a thread to see how long it has worked, the command or tool that runs now, and its latest steps. After two minutes without anything new, the thread says so: the command may just take long, or it may wait for something, such as a window to be closed. **Stop** ends it and keeps the work, and **Continue** starts it again.

## Complete and archive

When a conversation or session is done, point at it in the sidebar and press the check mark, or press Ctrl+E while it is open. It closes and moves to **Archived**, at the end of the sidebar. **Undo** shows for a few seconds.

- Nothing is deleted. Open **Archived** to read a conversation, or find it with Ctrl+K.
- Write in an archived conversation and it returns to its list. The same happens when a message arrives for it or when you continue it in the terminal. The arrow button on its row, or Ctrl+E, moves it back without a message.
- If the agent still works, or a message is not sent yet, the app asks first.
- In the sidebar, Ctrl+E completes the focused row and goes to the next one.

The archive belongs to the desktop app: the terminal still lists these sessions. A project is archived with [`/project archive`](projects.md).

## Rename, delete and reorder

Point at a project, a conversation or a session in the sidebar and press **…**, or right-click it.

- **Rename** changes the name on the spot. Enter saves it, and Esc keeps the old one.
- Drag a row to move it within its list. New conversations and sessions still come first. **Sort by latest** in the menu gives up your order and sorts that list by time again.
- **Delete** asks first. Deleting a project removes its conversation, threads, memory, rules and project files. Your own folders and the threads' git branches stay. Changes that a thread has not committed are lost, so the question names the threads that have any.

A project that is open in another program, such as a terminal, can't be deleted until it is closed there.

## Export

The arrow button at the top right of a conversation, `/export`, or **Export…** in the menu of a sidebar row saves the whole conversation as one file, also when it is not open. Choose the format in the save dialog:

- **Web page** (`.html`) opens in any browser, without a connection. It has all messages, thoughts, tool calls with their results, pictures and branches.
- **Markdown** (`.md`) is text to read, edit or give to another program. It has the current branch, with tool calls in folded parts, and only mentions pictures.
- **TauSharp session** (`.jsonl`) is the session itself. `/import` in the terminal reads it.

For a project, that is the conversation with the coordinator, without the threads' own conversations. An export has everything that was said and every output of a command, so look for passwords before you share it.

## Settings

Settings has providers and sign-in, the default provider and model for new sessions, appearance, extensions and shortcuts. Everything except the look of the app is stored in the [shared settings](settings.md). Theme, text size, noise-free conversations, the tray, window size, panel widths, open folders, the order of the sidebar and what is archived are in `desktop.json` in the agent directory.

### Keep running in the tray

Turn on **Appearance > Keep running in the tray**, and closing the window only hides it. Agents keep working, schedules run and phones stay connected. On macOS the icon is in the menu bar. This is off at first.

- Click the icon to open the window again. Starting TauSharp once more does the same, also with a folder. Windows 11 puts new icons behind the arrow next to the clock; drag it out to always see it.
- A red dot on the icon means that an agent is done or asks you something. Point at the icon to see which one.
- To end the app, right-click the icon and choose **Quit TauSharp**, or press Ctrl+K and type "quit". It asks first if agents still work.
- Some Linux desktops, such as GNOME, show such icons only with an extension. Without one, start TauSharp again to get the window back.

### Local models

**Providers** lists LM Studio, Ollama, llama.cpp and any other OpenAI-compatible server under **Local models**, and says which of them run now. Press **Connect** and confirm the address; most servers need no key. Load a model in the server, press **Check again**, and choose it like any other model. If the group is missing, turn on the **Local models** extension.

### Extensions

**Extensions** turns extensions, skills and prompt templates on and off, and finds, installs, updates and removes [packages](packages.md#in-the-desktop-app) of them. Extensions that have settings of their own add a page, listed under **From extensions**. A field is saved when you leave it or press Enter, and Esc takes a change back. `Ctrl K` finds these pages too.

### MCP servers

**MCP servers** adds, checks and changes the servers that give the agent more tools. See [MCP](mcp.md#in-the-desktop-app).

### Computer use

**Computer use** sets what new conversations may do with your screen, mouse and keyboard, and which model reads the screen. While a conversation may use them, a line above its message box says so, with a button that turns it off. See [Computer use](computer-use.md).

### Phone

**Phone** lets the [app for iPhone and Android](phone.md) connect to this computer and lists the phones that may. **Get the app for iPhone or Android** opens the page that says how to install it.

## Updates

When a newer [release](https://github.com/Berezhnyk/TauSharp/releases) exists, a card appears above **Settings**. **Update and restart** downloads it, closes the app, replaces it and opens the app again. You can keep working during the download. If an agent still works or a message is not sent yet, the update waits, or restarts at once when you say so. Your sessions are saved and stay in the sidebar.

**Settings > Updates** shows the installed version and what is new, looks for updates when you ask, and turns the automatic check off. **Get preview versions** also offers what is not released yet: a preview comes out every night after a change. Previews are tested less. Turned off again, the app waits for the next release.

The app and the `tausharp` command share one folder and are updated together, so close `tausharp` in your terminals first. On a Mac, the app that you [installed](macos.md) is replaced as a whole, after a check that the same developer signed the new one. An app that was built from source, or that may not write to its own folder, does not update itself. `tausharp update` does the same [in the terminal](cli.md#tausharp-update).

## Logs

**Settings > Logs**, or `/logs` in a session, shows what failed or took long, newest first: failed model requests and tools, answers and tools that took 30 seconds or more, warnings, exceptions, and errors that TauSharp worked around without a message. The terminal and project threads write to the same log. Click an event for its details.

**Export logs** saves all events as one text file to read or to attach to an issue, with the slowest steps on top and the end of `mcp.log`, where MCP servers report.

The log is in `logs/` in the agent directory, 6 MB at most. Your messages, the model's answers and the output of commands are not logged. Saved keys, and everything that looks like a key, token or password, are replaced by `[hidden]` before a line is written. Folder and file names, commands and error messages stay, and so does what MCP servers report, so check the file before you share it.

## Shortcuts

`Ctrl` is `Cmd` on macOS, except for `Ctrl+Tab`.

| Keys | Action |
|---|---|
| Ctrl+K | Search sessions and commands |
| Ctrl+N | New session |
| Ctrl+Shift+N | New conversation without a folder |
| Ctrl+O | Open a folder |
| Ctrl+Tab | Next open session |
| Ctrl+E | Complete the conversation, or move it back from **Archived** |
| Ctrl+B | Show or hide the sidebar |
| Ctrl+J | Show or hide the side panel |
| Ctrl+M | Choose a model |
| Ctrl+T | Next thinking level |
| Ctrl+, | Settings |
| F2 | Rename the focused sidebar row |
| Alt+Up, Alt+Down | Move the focused sidebar row |
| Delete | Delete the focused sidebar row, after a question |
| F11 | Full screen on or off |
| Shift+Enter | New line |
| Shift+Tab | From the message box to a question that waits |
| Esc | Stop the agent, or dismiss the question that has the keyboard |

The app does not read `keybindings.json`.

## Limits

- What an extension draws itself in the terminal, such as an overlay or its own editor, does not show in the app. That includes the model manager of [llama.cpp](llama-cpp.md), `/llama`; use it in the terminal. Questions, notices, status and text widgets of extensions do show.
