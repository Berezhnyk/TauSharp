# Command line

```text
Usage: tausharp [options] [--] [@files...] [messages...]
       tausharp <command> [options]

Commands:
  install <source> [-l]      Install a package (nuget:, npm:, git: or a path)
  remove <source> [-l]       Remove a package
  update [source|--extensions|--models|--all]
                             Update TauSharp, packages or model lists
  list                       List configured packages
  config [-l]                Turn extensions, skills, prompts and themes on or off
  auth login|logout <provider>, auth check|print-api-key|print-bearer-token
                             Manage credentials
  mcp                        Add, remove and check MCP servers, and sign in to them

Input and output:
  -p, --print                Run the prompts, print the answer and exit
  --mode <text|json|rpc>     Output format; rpc takes commands from stdin
  --export <file> [output]   Convert a session file to HTML, or Markdown for a .md file, and exit

Models:
  --model <pattern>          Model id or name, provider/id, optionally with :<thinking>
  --provider <name>          Look up --model only at this provider
  --api-key <key>            Use this key without storing it
  --thinking <level>         off, minimal, low, medium, high, xhigh or max
  --models <patterns>        Comma-separated models for switching
  --list-models [search]     List available models and exit

Sessions:
  -c, --continue             Continue the most recent session here
  -r, --resume               Choose a session to resume
  --session <path|id>        Open a session
  --session-id <id>          Open the session with this id, or create it
  --fork <path|id>           Copy a session into a new one
  --session-dir <dir>        Where sessions are stored
  --no-session               Do not store the session
  -n, --name <name>          Name the session

Tools:
  -t, --tools <list>         Only these tools, or +name and -name changes
  -xt, --exclude-tools <list>  Never these tools; * matches anything
  -nbt, --no-builtin-tools   Leave out the default built-in tools
  -nt, --no-tools            No tools at all

Resources:
  -e, --extension <source>   Load an extension: file, directory, package or builtin:<name>
  -ne, --no-extensions       Only load extensions given with -e
  --no-mcp                   Turn MCP support off
  --skill, --prompt-template, --theme <path>
                             Load a skill, prompt template or theme
  -ns, -np, --no-themes      Do not look for skills, prompt templates or themes
  --use-theme <name>         Theme for this run
  -nc, --no-context-files    Ignore AGENTS.md and CLAUDE.md

Other:
  --system-prompt <text|file>, --append-system-prompt <text|file>
  --agent-dir <dir>          Configuration directory instead of ~/.tausharp/agent
  --tui-mode <fullscreen|regular>
  -a, --approve              Trust this project for this run
  -na, --no-approve          Ignore settings and extensions of this project
  --offline                  No network access except to models
  --verbose                  Show more at startup
  -h, --help                 Show this help
  -v, --version              Show the version
```

Extensions can add options and commands; `tausharp --help` lists them too.

## Examples

```sh
tausharp "List the files here"                        # start with a prompt
tausharp -c                                           # go on with the last session of this directory
tausharp --model openai/gpt-5:high                    # provider, model and thinking level
tausharp --models "claude-*,openai/*"                 # models that ctrl+p goes through
tausharp --tools +grep,-write                         # change the default tools
tausharp -e ./my-extension.cs                         # try an extension
tausharp --mode json -p "Hi" | jq                     # events as JSON lines
tausharp --export session.jsonl page.html
```

`@file` puts the content of a text file or image into the prompt. Text on standard input comes before the prompt. Everything after `--` is a message, even if it starts with a dash.

## Tools

`read`, `bash`, `edit` and `write` are on by default. `grep`, `find`, `ls`, and `powershell` on Windows, can be added with `--tools +name` or the `defaultTools` [setting](settings.md#tools). Plain names replace the list. `--tools read,grep` therefore gives an agent that cannot change anything, as long as no extension adds tools.

## Enable codemode

With [codemode](codemode.md) the model can write scripts that call many tools at once. It turns itself on when an MCP server needs it. `--tools +codemode`, or `"defaultTools": ["+codemode"]` in the settings, turns it on always.

## `tausharp config`

Shows the extensions, skills, prompt templates and themes that were found, and turns them on and off with enter. `-l` stores the choice in the project. When not run in a terminal it prints the list; use `tausharp config disable extensions builtin:llama.cpp` in scripts.

## `tausharp update`

| Command | Updates |
|---|---|
| `tau update`, `tau --update` | TauSharp itself, also as `tau update --self` |
| `tau update --extensions` | All installed [packages](packages.md) without a fixed version |
| `tau update nuget:My.Package` | One package, also as `--extension nuget:My.Package` |
| `tau update --all` | TauSharp and all packages |
| `tau update --models` | The model lists |

`--force` installs TauSharp again when it is the latest version already. Packages of a project are left out until you trust the project; `--approve` includes them once.

Updating TauSharp itself installs the newest [release](https://github.com/Berezhnyk/TauSharp/releases) over the folder that `tausharp` runs from, together with the desktop app. Close other TauSharp windows and terminals first. The download is checked against its checksum and started once before anything is replaced, and the earlier version comes back if the installation fails. Your settings and sessions are elsewhere and stay as they are.

This works for an app from the [Windows installer](windows.md#installer), for the [Mac app](macos.md) and for an unpacked release archive in a folder that you may write to. Otherwise the command only names the new version. Previews are offered when you run one, unless the setting `updates.previews` says otherwise.

## Exit code

0 on success, 1 when the model or a command failed, 2 for wrong arguments.

## Environment variables

| Variable | Meaning |
|---|---|
| `TAUSHARP_AGENT_DIR` | Configuration directory instead of `~/.tausharp/agent` |
| `TAUSHARP_SESSION_DIR` | Where sessions are stored |
| `TAUSHARP_OFFLINE=1` | Same as `--offline` |
| `TAUSHARP_SKIP_VERSION_CHECK=1` | Do not look for a new version at the start |
| `TAUSHARP_UPDATE_URL` | Another address for the list of releases, in the format of GitHub's API. Updates install programs from there, so use only a server you trust |
| `TAUSHARP_CACHE_RETENTION=long` | Ask providers to keep prompt caches longer, where they offer it |
| `TAUSHARP_CLEAR_ON_SHRINK=1` | Same as the setting `terminal.clearOnShrink` |
| `TAUSHARP_DEBUG=1` | Full error traces |
| `VISUAL`, `EDITOR` | Editor for `ctrl+g` |
| `HTTPS_PROXY`, `HTTP_PROXY`, `NO_PROXY` | Proxy, unless the setting `httpProxy` is used |

[Models](models.md#providers) lists the variables with API keys.
