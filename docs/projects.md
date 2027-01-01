# Projects

An extension that turns a session into a project coordinator, modelled on Projects in Claude Code. You describe work in one conversation. The coordinator splits it into threads, each a separate agent with its own context, and tells you about results and questions. Threads share instructions, memory and files.

## Start

```
/project new Payments        create a project for this directory and open it
/project open Payments       open it later (or start with: tausharp --project Payments)
```

Then describe the work. The widget above the editor shows threads that are running or waiting for you.

| Command | What it does |
|---|---|
| `/project` | Overview by state |
| `/project instructions`, `/project goal <text>` | Standing rules and the goal for every new thread |
| `/project memory [path]`, `/project files` | What the project remembers and holds |
| `/project set <name> <value>` | Settings, for example `max-threads 5` or `propose-first on` |
| `/project usage`, `/project schedule` | Cost by thread, and scheduled tasks |
| `/project rename <name>`, `pause`, `resume`, `close`, `archive`, `unarchive <name>`, `delete <name>` | Manage the project |
| `/thread <id>` | Read a thread |
| `/thread open <id>`, `/thread back` | Send what you type to that thread, and return |
| `/thread answer <id> <answer or number>` | Answer its question or permission prompt |
| `/thread new`, `send`, `accept`, `stop`, `continue`, `resolve`, `reopen`, `rename` | Manage threads |

## How it behaves

- **Limit:** `max-threads` (3 by default) is enforced. Further threads wait in a queue. To limit all projects that are open in one TauSharp together, set `agents.maxRunning` in the [settings](settings.md); they then take turns.
- **Isolation:** in a git repository, each thread works in its own worktree on a branch `tausharp/...`. Uncommitted changes in your checkout are not visible there. Resolving a thread removes its worktree only when git finds nothing uncommitted, and keeps a branch that has commits.
- **Who said what:** messages carry their author, and quoted messages of yours are copied by the harness, not retold by a model. Only you can answer a thread's question or accept a suggestion.
- **Restarts:** threads run while TauSharp is open. They survive `/new` and `/reload`. After closing TauSharp, a running thread shows as interrupted and goes on with `/thread continue`, or by itself with `resume-interrupted on` when you open the project again. It does not go on by itself after TauSharp crashed three times in a row during its work, or when its conversation or working folder is gone.
- **Schedules:** they run only while the project is open. Missed runs count as one.
- **Pull requests:** when a thread reports one, the project checks it every two minutes with the `gh` command. Failed checks and comments from people with write access wake the thread. Merging stays with you.
- **Several conversations:** one process can run several projects, each in its own conversation. Closing a conversation stops only its own threads. A project can be open in one conversation at a time. When you switch the conversation to another session, its threads run on in the background.

## Across projects

Every conversation can look beyond itself, whether it coordinates a project, is a project's thread, or belongs to no project:

- **Ask about projects.** "What is Payments waiting for?" or "Which project decided on Markdown?" The agent reads the projects' goals, instructions, threads, memory and files with the tool `projects_look`. The project does not have to be open, and nothing in it changes. What was said to a coordinator is not included, only what is in the project's memory and threads.
- **Pass something on.** "Tell Payments that the API changed" or "Ask Docs when the guide is done." The tool `conversation_message` writes to a project, to one thread (`Payments#3`), or to a conversation outside projects.

You see each new message before it is sent, and can send it once or allow that project or conversation from then on. One answer to a message needs no confirmation. After six messages back and forth, you are asked again, so two agents can't talk forever. A message is a request from another agent and never counts as your approval.

A message arrives when the other conversation is open. The desktop app opens it in the background after a few seconds; without the app, it waits. A paused project takes its messages when it is resumed. `/project set project-messages off` turns messages to and from a project off.

A conversation outside projects can be written to once you have sent it a message, as long as its session exists. What it needs for that is in `~/.tausharp/agent/conversations/`.

Not included, because they belong to Claude's cloud service: cloud sandboxes, moving claude.ai chats into a project, plan limits, and organization settings.

State is in `~/.tausharp/agent/projects/<id>/`.
