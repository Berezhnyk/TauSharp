# Changelog

## Unreleased

- **Factory**: jobs that go on without the conversation. `/factory run <task>` gives an agent a task, and `/factory jobs`, `job`, `answer`, `cancel`, `retry` and `delete` manage them from any open TauSharp. A job survives a crash, asks when it needs a decision or reaches its cost limit, and with `--no-cloud` uses only models that you marked as local. [How it works](https://github.com/Berezhnyk/TauSharp/blob/main/docs/factory.md)
- Factory: `/factory run release-write-up <version>` drafts a blog post and short posts about a release, lets a second agent compare every claim with the code, and corrects them. It publishes nothing
- Projects: with `resume-interrupted on`, threads now also go on by themselves after you closed TauSharp normally, not only after a crash. A thread that was running in three crashes in a row, or whose conversation or working folder is gone, waits for you instead
- Projects: the new setting `agents.maxRunning` limits how many threads and agents of jobs work at the same time, all together. Without it, nothing changes
- Libraries: `AgentServices` can be disposed, which stops everything that still runs. Dispose it after the last session. `Host.CreateBuiltInExtensions` replaces `Host.BuiltInExtensions`

## 0.1.15

- Desktop app: creating a project now shows the full working folder it will use, with a Browse button to change it, and refuses a folder that does not exist. Project rows and the opened project header show the full folder too, and reopening a project whose folder is gone says so instead of silently opening in your home folder. Project data stays under `~/.tausharp/agent/projects`, separate from the working folder

## 0.1.14

- Desktop app: the thread panel folds its work details into a collapsible section, and the activity list stays in the order the work happened

## 0.1.13

- **Mac app**: TauSharp now comes as a disk image, `osx-arm64.dmg` for Apple chips and `osx-x64.dmg` for Intel. The app is signed and notarized by Apple, and updates itself. The archives stay, and folders from them go on updating. [How to install it](https://github.com/Berezhnyk/TauSharp/blob/main/docs/macos.md)
- Mac app: **Settings > Appearance > Use tau in Terminal** adds the commands `tau` and `tausharp`, without an administrator
- Mac app: the agent can control other apps with AppleScript, after macOS has asked you
- Desktop app on macOS: the agent finds programs from Homebrew and the API keys from your shell's files, also when you start the app from the dock
- Desktop app: **Settings > Appearance > Keep running in the tray** lets the app stay next to the clock when you close its window. Agents keep working and phones stay connected, and a red dot on the icon tells when one is done or asks you something. It is off at first. [How it works](https://github.com/Berezhnyk/TauSharp/blob/main/docs/desktop.md#keep-running-in-the-tray)
- Desktop app: Ctrl+K finds **Quit TauSharp**
- Phone app: **Cancel** stops connecting to a computer, and the page says that the phone has to be in the same Wi-Fi or connected to Tailscale
- Desktop app: **Settings > Phone** has a button that shows where to get the app for iPhone and Android
- Desktop app: **What is new** no longer touches **Update and restart** when the sidebar is wide
- Phone app: a finger on a message scrolls the conversation and no longer selects text. Holding a message still copies it, without a menu on top
- Desktop app: on a touch screen, a finger scrolls over text too, and a mouse or pen selects it

## 0.1.12

- **Android app**: the phone app is now also there for Android 8 and newer, with everything that the iPhone app does. [How to install it](https://github.com/Berezhnyk/TauSharp/blob/main/docs/phone.md#install-it-on-an-android-phone)
- Phone app: **Try the demo without a computer** shows what the app does, with made-up conversations
- Phone app: links to help and to the [privacy policy](https://github.com/Berezhnyk/TauSharp/blob/main/docs/privacy.md), and before you connect it says where your messages go
- iPad: pages are no longer stretched over the whole width
- Desktop app: a selection can go through several paragraphs, lists, tables, code blocks and messages, and Ctrl+C or the right-click menu copies all of it. Shift and a click extends it, and holding the pointer above or below the conversation scrolls on
- Selecting inline code no longer changes its size, and selected text keeps its colors
- A project that gets its first settings or extensions while it is open, for example with `git pull`, now needs your [trust](https://github.com/Berezhnyk/TauSharp/blob/main/docs/security.md#project-trust) before they load

## 0.1.10

- iPhone app: the images, videos and documents of an answer open on the phone. Images show themselves below the answer, and a tap loads a file from the computer into the iPhone's preview, which can also save or send it. Markdown, text, source code and links to files open too. Needs this version on the computer as well. [How it works](https://github.com/Berezhnyk/TauSharp/blob/main/docs/phone.md#files)
- iPhone app: what you completed on the computer is under **Archived**, at the end of **See all**. A new message moves a conversation back. The first page says so when nothing is recent, instead of only showing **See all**
- Desktop app: two quick changes on the settings page of an extension no longer undo each other

## 0.1.9

- Desktop app: images, videos and documents that the agent made show up as cards below its answer and open in the app. The viewer shows images, video, audio, PDF, Word, Excel, PowerPoint, CSV, Markdown, web pages and text. Links to files in an answer, pictures in a message and the files in the side panel open there too. [What it shows](https://github.com/Berezhnyk/TauSharp/blob/main/docs/desktop.md#images-videos-and-documents)
- Faster and lighter. Long answers take a fraction of the processor time, because their text is no longer copied for every new piece. Long conversations open faster and need less memory: in full screen the terminal shows the end first and adds the rest when you scroll up or search. The start is faster too, because model lists are read when they are needed
- Extensions can call `ctx.Session.LastEntryOf("my-type")` to find their newest entry without reading the whole conversation
- Desktop app: complete a conversation or session with the check mark on its sidebar row, the one above it, Ctrl+E or `/complete`. It moves to **Archived** at the end of the sidebar and comes back when it goes on
- Desktop app: conversations are quieter. One line counts tool calls and threads instead of listing every thought and tool call, and **More** shows them all. **Settings > Appearance > Noise-free conversations** turns this off. The iPhone app shows the same
- The command is also available as `tau`. `tausharp` stays
- `tau --update` updates TauSharp, as `tau update` does. The options of `update` work as in pi: `--self`, `--extension <source>`, and `--force` to install the current version again. `--all` no longer refreshes the model lists, which `--models` does
- `tau update --extensions` says which packages changed, from which version to which
- A preview version comes out every night after a change. **Settings > Updates > Get preview versions** offers it

## 0.1.8

- Extensions can add their own page to the settings: in the desktop app under **Settings > From extensions**, and in the terminal in `/settings`. [How to make one](https://github.com/Berezhnyk/TauSharp/blob/main/docs/extensions.md#settings-page)

## 0.1.7

- Desktop app: **Settings > Extensions > Find more**, or `/extensions`, finds extensions on nuget.org and installs them. It shows who published them and asks first. Installed packages can be updated and removed there too
- Authors publish an extension on nuget.org with the package type `TauSharpExtension`. [How to make one](https://github.com/Berezhnyk/TauSharp/blob/main/docs/packages.md#on-nugetorg)
- The TauSharp libraries are on nuget.org, starting with `TauSharp.Extensibility` for people who write extensions
- iPhone app: a new first page where you write right away, with what needs you and your recent work above the message box. **See all** has the full list
- iPhone app: choose the model and its effort, for a new conversation or an open one, below the message box or with `/model`
- Desktop app: **Settings > Updates > Get preview versions** offers new versions before their release
- Desktop app: a conversation that a message woke up is marked as unread even when its answer was very fast

## 0.1.6

- **iPhone app**: read your projects, conversations and sessions, write messages, answer questions and start new work from the phone, while the agents keep running on your computer. It connects directly over your own Wi-Fi or Tailscale. Turn it on in **Settings > Phone** and scan the code. [How to install it](https://github.com/Berezhnyk/TauSharp/blob/main/docs/phone.md)

## 0.1.5

- Desktop app: **Settings > MCP servers**, or `/mcp`, adds, changes and removes MCP servers: programs, web addresses, and configuration pasted from a server's instructions. It shows which servers work and why others don't, signs you in, and turns servers and single tools on and off, for all folders or one
- Desktop app: export a whole conversation with the button above it, `/export` or the sidebar menu, as a web page, Markdown or session file. A dialog asks where to save. Before, `/export` wrote a web page into the project folder without asking
- `/export talk.md` and `tausharp --export session.jsonl talk.md` write Markdown
- Desktop app: all drop-downs and menus look the same. A fill shows where you are, and a check mark shows the current choice
- Desktop app: the outline that shows where the keyboard is no longer has its edges cut off
- Desktop app: switching an extension or a skill in the settings no longer moves the page. The button "Reload sessions" appears in the title bar
- Computer use on Windows: Paint no longer hangs when its dialog "Edit colors" is open
- The skill for Paint works with the names of the user's language, colors the ground up to the edges and draws stripes as lines, so that they do not run together

## 0.1.4

- Computer use on Windows: after its steps the agent gets the controls that changed, such as the selected tool, and it can read the list of controls alone. Both take no vision model
- Computer use on Windows: sliders and number fields are set to an exact value, and windows are maximized, in one step
- Computer use: a look at a finished drawing sends only the canvas, in one request instead of two
- Computer use: TauSharp tells you when a local vision model writes unusually slowly, which mostly means that it does not run entirely on the graphics card
- Computer use: clicks take about half the time and strokes about a quarter
- Computer use: the agent draws soft curves from a few points
- Computer use: the agent colors a part of a drawing in one step, over whatever is below it, so outlines may cross
- Computer use: drags have a simpler form. A wrong one is found before the first step, and the agent gets a correct example
- The skill for Paint draws freehand, from back to front, so that small models can follow it too. It sets the brush size directly and checks a drawing once instead of after each part

## 0.1.3

- Desktop app: **Conversations** in the sidebar start without a folder and belong to no project
- Every conversation can answer questions about your projects: their goals, threads, open questions, memory and files
- Conversations can write to each other across projects: to a project, to one of its threads, or to a conversation outside projects. You confirm a new exchange, and the desktop app opens a closed conversation to take its message
- Desktop app: rename, delete and reorder projects and conversations in the sidebar, with the mouse or the keyboard. Before a project is deleted, the app says what goes with it
- `/project rename <name>`
- Deleting a project frees its threads' branches, so that git can check them out again
- Desktop app: drag the edge of the sidebar or the side panel to change its width. Double-click the edge to reset it
- Computer use: when it is off, the agent asks you to allow it. Before, it did not know about it and helped itself with scripts
- Computer use: threads of a project may use it when their conversation may, and ask otherwise. Before, they never could
- Computer use: many clicks, keys and drawn lines in one step, with a look at the result at the end. The agent can also open programs and bring windows to the front
- Computer use on Windows: the frame, its label and the ring around the pointer are larger, clicks stay visible for a moment, and the frame is around the window that the agent uses
- Computer use: models that see the screen themselves get a sharper picture of very wide screens, and state positions in the picture that they see
- Computer use on Windows: lines and drags work in programs that ignored them, such as the Paint of Windows 11
- Computer use on Windows: the agent gets the names, places and states of buttons and fields from the system, so it knows which tool is selected and what a dialog asks, and hits small icons
- Computer use on Windows: the agent gets the exact edges of large areas such as the canvas of Paint, and clicks shapes and other list entries by name without the vision model
- Computer use on Windows: a skill for Paint tells the agent how to draw there quickly, with filled shapes and many of them in one step
- Computer use: a vision model that repeats itself is stopped, and the agent does only what was asked, for example without saving on its own
- Computer use: fewer requests to the vision model when writing takes it longer than looking, and answers with the edges of large areas
- An installer for Windows, `tausharp-<version>-win-x64-setup.exe`: start menu, `PATH`, and removal in the Windows settings. An installed app still updates itself
- Desktop app: questions are answered with the keyboard: arrow keys and Enter, a number for short lists, Esc to dismiss. Long lists, such as models, are filtered by typing. A question does not take the keyboard while you write a message; Shift+Tab goes to it
- Desktop app: arrow keys also choose the thinking level, sections and segments in the settings, and answers to a thread's question. A list that closes gives the keyboard back

## 0.1.2

- Desktop app: mentions of a thread in a project's conversation, such as "Thread #8", are links that open it
- Desktop app: copied messages keep the text of their links
- Desktop app: **Settings > Logs** shows failed requests and tools, slow steps, exceptions and errors that TauSharp worked around, and exports them as one text file. Credentials are left out
- Desktop app: choosing a model no longer holds up the window when a provider has hundreds of models, and names that start with what you type come first
- Computer use on Windows: a yellow frame and a label show which screen or window the agent is looking at, and a ring marks the pointer while the agent uses it
- Computer use: the vision model gets a small picture first and then only the part that matters in full sharpness, which is much faster with local models
- Computer use on Windows: the agent can look at a single window

## 0.1.1

First version with downloads.

- Saving a setting on Windows no longer fails when another program has the file open for a moment
- An MCP server that has stopped is reported clearly

## 0.1.0

First version: a port of [pi](https://github.com/earendil-works/pi) to C# and .NET 11.

- Terminal interface, `--print`, JSON and RPC modes, HTML export
- Sessions in pi's file format, with branches, summaries and compaction
- 42 providers, image and decision models, prompt cache warming
- Extensions in C#, as source files or assemblies; skills, prompt templates, themes; packages from NuGet, npm and git
- Built-in extensions: MCP, codemode, tool search, local models (LM Studio, Ollama and others), llama.cpp, projects, computer use
- Updates from GitHub releases, in the desktop app and with `tausharp update`

Different from pi:

- pi's TypeScript extensions do not run. Its skills, prompt templates, themes, `models.json`, `mcp.json` and session files do.
- Account sign-in is built in for OpenRouter and ChatGPT. Others need your own client id in `models.json`.
- Not included: the Radius gateway, sign-in with Google AI Ultra, Anthropic workload identity, WebSocket transport, and model lists from pi's server
