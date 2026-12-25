# Skills, prompt templates and context files

All three are Markdown files. `/reload` reads them again.

| | Yours | The project's (after [trust](security.md#project-trust)) |
|---|---|---|
| Skills | `~/.tausharp/agent/skills/`, `~/.agents/skills/` | `.tausharp/skills/`, `.agents/skills/` here and in parent directories up to the repository root |
| Prompt templates | `~/.tausharp/agent/prompts/` | `.tausharp/prompts/` |
| Context files | `~/.tausharp/agent/AGENTS.md` | `AGENTS.md` here and in parent directories |

[Settings](settings.md#resources), [packages](packages.md), extensions and the options `--skill` and `--prompt-template` can add more.

## Skills

A skill is a directory with instructions for one kind of work. The model sees only the name and description, and reads the rest when it needs it.

```markdown
---
name: release
description: Publish a new version. Use when asked to release or tag a version.
---
1. Run `scripts/check.sh` in this skill's directory.
2. ...
```

Save it as `skills/release/SKILL.md`, next to any scripts it uses. `/skill:release 2.1` loads it yourself, with `2.1` as the request. `disable-model-invocation: true` hides it from the model. This is the [Agent Skills](https://agentskills.io/specification) format, so skills made for other agents work.

Names have lowercase letters, digits and hyphens. A skill without a description is not loaded. When two have the same name, the first one found is used and the other reported.

## Prompt templates

`prompts/review.md` becomes the command `/review`:

```markdown
---
description: Review staged changes
argument-hint: "[focus]"
---
Review the staged changes. Focus on ${1:-correctness and error handling}.
```

| Write | Get |
|---|---|
| `$1`, `$2` | One argument. Quotes group words. |
| `$@`, `$ARGUMENTS` | All arguments |
| `${1:-text}` | The argument, or the text without one |
| `${@:2}`, `${@:2:3}` | From the second argument on, at most three of them |

## Context files

Their text is in every system prompt, so keep them short. In each directory the first of `AGENTS.override.md`, `AGENTS.md` and `CLAUDE.md` is used. `--no-context-files` leaves them out.

## System prompt

`SYSTEM.md` in `~/.tausharp/agent` or `.tausharp` replaces the introduction and rules of the system prompt, and `APPEND_SYSTEM.md` adds to it. The options `--system-prompt` and `--append-system-prompt` do the same for one run.
