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
| `/project pause`, `resume`, `close`, `archive`, `unarchive <name>`, `delete <name>` | Manage the project |
| `/thread <id>` | Read a thread |
| `/thread open <id>`, `/thread back` | Send what you type to that thread, and return |
| `/thread answer <id> <answer or number>` | Answer its question or permission prompt |
| `/thread new`, `send`, `accept`, `stop`, `continue`, `resolve`, `reopen`, `rename` | Manage threads |

## How it behaves

- **Limit:** `max-threads` (3 by default) is enforced. Further threads wait in a queue.
- **Isolation:** in a git repository, each thread works in its own worktree on a branch `tausharp/...`. Uncommitted changes in your checkout are not visible there. Resolving a thread removes its worktree only when git finds nothing uncommitted, and keeps a branch that has commits.
- **Who said what:** messages carry their author, and quoted messages of yours are copied by the harness, not retold by a model. Only you can answer a thread's question or accept a suggestion.
- **Restarts:** threads run while TauSharp is open. They survive `/new` and `/reload`. After closing TauSharp, a running thread shows as interrupted and goes on with `/thread continue`, or by itself with `resume-interrupted on`.
- **Schedules:** they run only while the project is open. Missed runs count as one.
- **Pull requests:** when a thread reports one, the project checks it every two minutes with the `gh` command. Failed checks and comments from people with write access wake the thread. Merging stays with you.
- **Several conversations:** one process can run several projects, each in its own conversation. Closing a conversation stops only its own threads. A project can be open in one conversation at a time. When you switch the conversation to another session, its threads run on in the background.

Not included, because they belong to Claude's cloud service: cloud sandboxes, moving claude.ai chats into a project, plan limits, and organization settings.

State is in `~/.tausharp/agent/projects/<id>/`.
