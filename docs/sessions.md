# Sessions

Every conversation is saved as it happens. `tausharp -c` goes on with the last one of this directory, `tausharp -r` or `/resume` lets you choose.

## Go back and branch

A session is a tree. `/tree` (or `escape` twice) shows it. Choose an earlier point to go on from there; what came after stays in the file as another branch. TauSharp offers to summarize the branch that you leave, so that the model knows what was tried.

| Command | Result |
|---|---|
| `/tree` | Another point in the same session. `shift+l` puts a label on an entry. |
| `/fork` | A new session that ends before one of your messages, which comes back into the editor |
| `/clone` | A copy of the session at its current point |
| `tausharp --fork <id>` | A copy of a session, also of another project |

Files on disk do not go back with the conversation. The example extension `git-checkpoint.cs` can do that.

## Compaction

When less than `compaction.reserveTokens` of the context is free, or the provider says that it is full, the model writes a summary of the older messages and works on with it and the recent messages. `/compact` does it now; `/compact keep the API decisions` tells it what matters. Nothing is lost from the file: `/tree` still shows everything.

## Names, export and sharing

`/name` gives the session a name, `/session` shows its size and cost. `/export` writes an HTML page. `/export talk.md` writes Markdown, and `/export copy.jsonl` the session file itself, which `/import` reads. The page and the session file hold all branches; Markdown holds the current one, with everything from before a compaction. In the [desktop app](desktop.md#export), a dialog asks where to save. `/share` uploads the page as a secret GitHub gist with the `gh` command. Anyone with the address can read it, so look for passwords in the output of commands first.

## File format

Sessions are in `~/.tausharp/agent/sessions/<directory>/<time>_<id>.jsonl`, one JSON object per line. The format is version 3 of pi's session files, so both programs read them. The first line is the header:

```json
{"type":"session","version":3,"id":"...","timestamp":"2026-12-25T10:00:00.000Z","cwd":"/work/app"}
```

It has `parentSession` when it was copied from another one. Every other line has `type`, `id`, `parentId` and `timestamp`. The branch from the last entry to the root is the conversation.

| `type` | Holds | The model sees it |
|---|---|---|
| `message` | `message` with the `role` `user`, `assistant`, `toolResult`, `system` or `bashExecution` | yes |
| `custom_message` | A message from an extension: `customType`, `content`, `display`, `details` | yes |
| `compaction` | `summary`, `firstKeptEntryId`, `tokensBefore`, `systemMessage` | the summary, in place of what is before `firstKeptEntryId` |
| `branch_summary` | `summary`, `fromId` | yes |
| `context_edit` | `targetId`, `replacement`; `null` hides that entry from the model | its effect |
| `model_change`, `thinking_level_change` | `provider` and `modelId`, or `thinkingLevel` | no |
| `usage` | Cost of other requests: `kind`, `provider`, `model`, `usage` | no |
| `custom` | State of an extension: `customType`, `data` | no |
| `label`, `session_info` | `targetId` and `label`, or `name` | no |

System messages hold the parts of the prompt in `sections`, and `toolsAdded` and `toolsRemoved`. Later ones change only the sections that they name.
