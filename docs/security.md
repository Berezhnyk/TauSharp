# Security

The agent runs commands and changes files with your permissions, and **does not ask first**. Text in files, web pages and command output can mislead a model into doing harm. Only the limits of your user account, container or virtual machine hold it back.

- For work with untrusted content or without supervision, run TauSharp in a container or virtual machine with only the files and credentials it needs.
- Use version control, and look at changes before you publish them.
- Extensions and packages run inside TauSharp with the same permissions. Install only what you trust.
- `--tools read,grep,find,ls` gives an agent that can only read. The example extensions `permission-gate.cs` and `protected-paths.cs` ask or refuse in some cases. They catch mistakes, not a determined attack.
- [Jobs](factory.md) go on while you do something else, with the tools and the trust of the conversation that started them. `--no-cloud` keeps a job away from cloud models, not from the internet.

## Project trust

A repository can contain settings and extensions for TauSharp, and extensions are programs. They are only loaded when you trust the directory. This concerns `.tausharp/` with `settings.json`, `mcp.json`, `extensions`, `skills`, `prompts`, `themes`, `SYSTEM.md` and `APPEND_SYSTEM.md`, and `.agents/skills`.

The first start in such a directory asks. If the files appear while the directory is open, for example with `git pull`, the next reload or new session asks. `/trust` changes the answer, which is saved in `trust.json` and also holds for directories below. Without a terminal, nothing is loaded unless you decided earlier, use `--approve`, or set `defaultProjectTrust` to `always`.

`AGENTS.md` and `CLAUDE.md` are read without trust, because they are only text for the model. `--no-context-files` leaves them out. Trust says nothing about what the agent may do later.

## Phones

The desktop app can let your [phone](phone.md#safety) use its agents. That is off until you turn it on in **Settings > Phone**. Only phones that scanned a code there get in, only from private networks and Tailscale, and only encrypted. A phone that is connected can do what you can do in a conversation, so remove it there when you lose it.

## Data

Prompts, files the agent reads and command output go to the provider of the chosen model. At the start, TauSharp asks GitHub whether there is a new version; `--offline`, `TAUSHARP_SKIP_VERSION_CHECK=1` or the setting `updates.check` stops that. The desktop app also asks every few hours while it is open. Updates come from [GitHub](https://github.com/Berezhnyk/TauSharp/releases) over HTTPS and are checked against the checksum GitHub lists; they have no signature of their own. `TAUSHARP_UPDATE_URL` replaces that address and also decides the checksum, so set it only to a server you trust. There is no telemetry.

Credentials are in `~/.tausharp/agent/auth.json`, readable only by you but not encrypted. Session files contain everything the agent saw. The [log](desktop.md#logs) has commands, file names and error messages, but no conversations, and credentials are left out.
