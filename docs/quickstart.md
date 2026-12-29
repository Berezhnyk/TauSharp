# Quickstart

## Install

On Windows, download `tausharp-<version>-win-x64-setup.exe` from the [releases](https://github.com/Berezhnyk/TauSharp/releases) and run it. On a Mac, download `tausharp-<version>-osx-arm64.dmg`, or `osx-x64.dmg` for an Intel processor, open it and drag TauSharp to Applications. **Settings > Appearance > Use tau in Terminal** adds the command. On Linux, unpack the archive and put its folder on your `PATH`. None of them needs a .NET installation. To build it yourself, see the repository's README.

On Windows, also install [Git for Windows](https://git-scm.com/download/win): the agent runs commands with its Bash. See [Windows](windows.md). There is also a page about [macOS](macos.md).

There is also an app for iPhone and Android, which connects to the desktop app. See [how to install it](phone.md).

## Sign in

Start `tau` (or `tausharp`, the same command) in a project directory and type `/login`. Choose an account or enter an API key. You can also set the key as an environment variable, such as `ANTHROPIC_API_KEY`. See [Models](models.md) for all providers and local models.

Type `/model` to choose a model. `ctrl+s` in that list also makes it the default.

## Work

Write what you want and press enter. The agent has four tools: `read`, `bash`, `edit` and `write`. It does not ask before it uses them, so read [Security](security.md) first.

| Do this | With |
|---|---|
| Mention a file | `@` and part of its name |
| Run a command yourself | `!command`, or `!!command` to keep the output from the model |
| New line | `shift+enter` or `ctrl+j` |
| Paste an image | `ctrl+v` (`alt+v` on Windows) |
| Stop the agent | `escape` |
| Say something while it works | `enter`: it sees it after the current step |
| Queue the next request | `alt+enter` (`ctrl+q` on Windows): it sees it when it is done |
| Go back to an earlier point | `escape` twice, or `/tree` |
| See all shortcuts | `/hotkeys` |

`/` lists all commands. The most useful ones are `/new`, `/resume`, `/tree`, `/fork`, `/compact`, `/settings` and `/export`.

## Tell it about your project

Put an `AGENTS.md` file in the project with what the agent should know: how to build and test, and rules to follow. `CLAUDE.md` works too. See [context files](resources.md#context-files).

## Without the terminal interface

```sh
tausharp -p "Explain this error" < build.log
tausharp -p --model sonnet:high @src/Parser.cs "Find bugs in this file"
tausharp -p --tools read,grep "Where are passwords checked?"
```
