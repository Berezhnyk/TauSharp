# Factory

Jobs that go on without the conversation that started them. A job is a plan of steps. Code does the steps that need no model, and each other step gets an agent of its own. You see the progress as text, answer questions, and get files at the end.

```
/factory run Update the examples to the new API and check that they build
/factory run release-write-up 1.2.0
/factory jobs
```

| Command | What it does |
|---|---|
| `/factory run [options] <task>` | Gives one agent a task |
| `/factory run [options] <workflow> ...` | Starts a plan that comes with TauSharp, see [below](#release-write-up) |
| `/factory jobs`, `/factory job <id>` | All jobs; the steps, files and cost of one |
| `/factory answer <id> <text or number>` | Answers its question |
| `/factory cancel <id>` | Stops it |
| `/factory retry <id> [step]` | Runs what failed again |
| `/factory delete <id>` | Removes it with its files and the conversations of its agents |

| Option, before the task | Meaning |
|---|---|
| `--no-cloud` | Only models that you marked as local, see [below](#without-cloud-models) |
| `--model <provider/id>` | Instead of the model of the conversation |
| `--cost <dollars>` | Asks you before the job costs more. 5 dollars without it |
| `--wait` | Returns when the job is done or asks something, for scripts: `tausharp -p "/factory run --wait ..."` |

## How it behaves

- **Which TauSharp runs it:** the first one that is open, whether it is the desktop app or a terminal. All others can start, answer and cancel jobs too. When that one closes, another open one takes over within seconds. With none open, jobs wait.
- **Rights:** a job gets the model, the tools and the project trust of the conversation that started it, and never more. It is not kept in a sandbox: an agent with `bash` can do what you can do, as in [every conversation](security.md).
- **Files:** in a git repository each agent works in a worktree of its own, without your uncommitted changes. What it leaves there stays on a branch `tausharp/factory-...`, and the job says where. Outside git, agents share your folder. A later step gets copies of the files and the short results of the steps it needs, not their conversations.
- **Results:** a step has succeeded only when its agent delivered a result and every required file. An agent that stops without that is reminded once, and then the step has failed. Steps that need it are skipped.
- **After a crash:** finished steps stay finished. An interrupted agent goes on in its own conversation and is told to check what it did last. If its conversation or folder is gone, or TauSharp crashed three times during the step, the job asks you.
- **Cost:** a job over its limit stops its agents and asks. A model without a known price counts tokens instead, up to 5 million, or 20 million for the release write-up. Every request counts its whole conversation, so a long one adds up quickly. One answer that is already on its way can go over the limit.
- **Who sees it:** progress and results appear in the conversation that started the job. Its model does not get them.

The most agents at the same time is `factory.maxRunning` in the [settings](settings.md), 3 by default. Everything is in `~/.tausharp/agent/factory`. If the database there is damaged, only Factory stops working.

## Without cloud models

With `--no-cloud`, TauSharp refuses every request of the job to a provider that you have not marked as local. That includes summaries, and models that an extension chooses. Mark providers in `~/.tausharp/agent/settings.json`:

```json
{ "factory": { "localProviders": ["ollama", "lm-studio"] } }
```

An address on your own computer is not enough, because Ollama can pass requests on to its cloud. Its models whose names end with `cloud` stay refused.

This is about models only. Commands, extensions and MCP servers of the job can still use the internet. Start it from a conversation with fewer tools if they should not.

## Release write-up

`/factory run release-write-up <version>` writes a blog post and short posts for dev.to and Reddit about a release, and checks them. Start it in the git repository, once the release has a tag such as `v1.2.0`.

1. Code collects the changelog entry, the merged changes since the release before, and the changed documentation.
2. Two agents write, one the blog post and one the short posts.
3. Another agent, which did not see them write, compares every claim with the code as it was at that release.
4. An agent corrects what it found.
5. Code checks the links and lengths, and puts the texts, the list of errors and a report into one folder.

To check links, TauSharp opens each web address in the texts. It publishes nothing. Read the texts before you do.
