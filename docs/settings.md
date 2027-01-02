# Settings

Settings are JSON. `/settings` changes the common ones.

| File | Applies to |
|---|---|
| `~/.tausharp/agent/settings.json` | You |
| `.tausharp/settings.json` | The project, once you [trust](security.md#project-trust) it. Wins over yours; objects are merged. |

Dots in the names below stand for nested objects: `compaction.enabled` is `{"compaction": {"enabled": true}}`. Extensions can read any key of their own.

Other files in `~/.tausharp/agent`: `auth.json` (credentials), `models.json` ([Models](models.md)), `keybindings.json` ([Key bindings](keybindings.md)), `mcp.json` ([MCP](mcp.md)), `computer-use.json` ([Computer use](computer-use.md)), `trust.json`, and the directories `logs` ([Logs](desktop.md#logs)), `extensions`, `skills`, `prompts`, `themes`, `sessions` and `factory` ([Factory](factory.md)).

## Model

| Setting | Default | Meaning |
|---|---|---|
| `defaultProvider`, `defaultModel` | automatic | Model of new sessions |
| `defaultThinkingLevel` | `"medium"` | `off`, `minimal`, `low`, `medium`, `high`, `xhigh` or `max` |
| `modelThinkingLevels` | | Thinking level by `provider/model` |
| `thinkingBudgets` | | Tokens for `minimal`, `low`, `medium`, `high`, for models that take a budget |
| `enabledModels` | all | Patterns of models that `ctrl+p` goes through, as in `--models` |
| `cacheWarming` | `"idle"` | Keeps prompt caches alive with small requests when that is cheaper: `off`, `streaming` (only while the agent works) or `idle` (up to 30 minutes after). Your settings only. |
| `notices.cacheMisses`, `notices.cacheWarming`, `notices.compactionCosts` | `false` | Show these costs in the conversation |

## Conversation

| Setting | Default | Meaning |
|---|---|---|
| `steeringMode`, `followUpMode` | `"one-at-a-time"` | How queued messages are delivered; the other choice is `all` |
| `compaction.enabled` | `true` | Summarize old messages when the context is nearly full |
| `compaction.reserveTokens` | `16384` | Compaction starts when less than this is free |
| `compaction.keepRecentTokens` | `20000` | What stays word for word |
| `compaction.modelOverrides` | | The two values above by `provider/model` |
| `branchSummary.skipPrompt` | `false` | Do not offer a summary when you leave a branch |
| `branchSummary.reserveTokens` | `16384` | Room for that summary |
| `sessionDir` | | Where sessions are stored |
| `agents.maxRunning` | `0` | How many threads of [projects](projects.md) and agents of [jobs](factory.md) may work at the same time, all together. `0` leaves it to the limit of each project and of jobs |
| `factory.maxRunning` | `3` | How many agents of [jobs](factory.md) may work at the same time. Your settings only. |
| `factory.localProviders` | | Providers that run on your own computers, for [jobs without cloud models](factory.md#without-cloud-models). Your settings only. |

## Tools

| Setting | Default | Meaning |
|---|---|---|
| `defaultTools` | `["read", "bash", "edit", "write"]` | Plain names replace the list; `+name` and `-name` change it |
| `shellPath` | automatic | Bash to use |
| `shellCommandPrefix` | | Put before every command, for example `shopt -s expand_aliases; . ~/.aliases;` |
| `images.autoResize` | `true` | Make large images smaller before they are sent |
| `images.blockImages` | `false` | Never send images |
| `codemode.mode`, `codemode.inlineBudget` | `"on"`, `0` | See [codemode](codemode.md) |

## Network

| Setting | Default | Meaning |
|---|---|---|
| `httpProxy` | | Proxy URL. Your settings only. |
| `updates.check` | `true` | Look for a new version at the start |
| `updates.previews` | on in a preview | Also offer versions that are not released yet |
| `httpIdleTimeoutMs` | `300000` | Give up when a provider sends nothing for this long; `0` or `"disabled"` never does |
| `retry.enabled` | `true` | Try again after temporary failures |
| `retry.maxRetries`, `retry.baseDelayMs`, `retry.maxAgentDelayMs` | `3`, `2000`, `60000` | How often, and how long to wait; the wait doubles each time |
| `retry.provider.maxRetries` | `0` | Extra attempts for each single request |
| `retry.provider.maxRetryDelayMs` | `60000` | Longest wait a server may ask for; `0` accepts any |

## Logs

| Setting | Default | Meaning |
|---|---|---|
| `logs.slowMs` | `30000` | Answers and tools that take at least this long are [logged](desktop.md#logs) as slow; `0` logs all. Your settings only. |

## Terminal

| Setting | Default | Meaning |
|---|---|---|
| `theme` | `"system"` | Name of a [theme](themes.md), or `light/dark` to follow the terminal |
| `tuiMode` | `"fullscreen"` | `regular` writes into the terminal's own scrollback |
| `quietStartup` | `false` | `true` hides the header, `"header"` only the list of resources |
| `hideThinkingBlock` | `false` | |
| `doubleEscapeAction` | `"tree"` | Also `fork` or `none` |
| `treeFilterMode` | `"default"` | `no-tools`, `user-only`, `labeled-only` or `all` |
| `externalEditor` | `$VISUAL`, `$EDITOR` | Command for `ctrl+g` |
| `autocompleteMaxVisible` | `5` | 3 to 20 |
| `editorPaddingX`, `outputPad` | `0`, `1` | Space at the sides |
| `showHardwareCursor` | `false` | Use the terminal's own cursor |
| `fullscreenExitOutput` | `"transcript"` | What stays on the screen at the end; `resume-hint` prints only how to go on |
| `fullscreenScrollbar` | `"auto"` | `always` or `hidden` |
| `fullscreenCopyOnSelect` | `true` | |
| `fullscreenWheelScrollLines` | `"auto"` | 1 to 100 |
| `markdown.mermaid` | `"streaming"` | Draw Mermaid diagrams: while they arrive, `final` only when complete, or `off` |
| `markdown.codeBlockIndent`, `markdown.showLinkUrls` | two spaces, `false` | |
| `terminal.showImages`, `terminal.imageWidthCells` | `true`, `60` | |
| `terminal.images`, `terminal.hyperlinks`, `terminal.trueColor` | `"auto"` | Override what was detected. `images` takes `kitty`, `iterm2` or `false`. |
| `terminal.showTerminalProgress`, `terminal.clearOnShrink` | `false` | |

## Resources

| Setting | Default | Meaning |
|---|---|---|
| `packages` | | See [Packages](packages.md) |
| `extensions`, `skills`, `prompts`, `themes` | | More files or directories. `!pattern` leaves out matches, `-path` one file and `+path` keeps one. `-builtin:mcp` turns off a built-in extension. |
| `enableSkillCommands` | `true` | Offer skills as `/skill:name` |
| `defaultProjectTrust` | `"ask"` | `always` or `never`. Your settings only. |
