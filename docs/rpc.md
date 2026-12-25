# JSON and RPC

`tausharp --mode json -p "..."` prints what happens as JSON, one object per line, and ends. `tausharp --mode rpc` also takes commands on its standard input, so that programs in any language can use it. Both formats are those of pi.

Split the output only at `\n`. Other Unicode line separators can be inside strings.

## Events

| `type` | Fields |
|---|---|
| `agent_start`, `agent_end` | `messages`, `willRetry` |
| `agent_settled` | `aborted`. The agent is done, retries and queued messages included. |
| `turn_start`, `turn_end` | `message`, `toolResults` |
| `message_start`, `message_end` | `message` |
| `message_update` | `assistantMessageEvent`, `usage` |
| `tool_execution_start` | `toolCallId`, `toolName`, `args` |
| `tool_execution_update`, `tool_execution_end` | `partialResult`, or `result`, `isError`, `durationMs` |
| `queue_update` | `steering`, `followUp` |
| `entry_appended` | `entry`, a line of the [session file](sessions.md#file-format) |
| `compaction_start`, `compaction_end` | `reason`; `result`, `aborted`, `willRetry`, `errorMessage` |
| `auto_retry_start`, `auto_retry_end` | `attempt`, `maxAttempts`, `delayMs`, `errorMessage`; `success`, `finalError` |
| `summarization_retry_scheduled`, `summarization_retry_finished` | The same for summaries |
| `session_info_changed`, `thinking_level_changed` | `name`; `level` |
| `bash_execution_update` | `delta`, `id` of the `bash` command (RPC only) |

`assistantMessageEvent` has only what is new:

| `type` | Fields besides `contentIndex` |
|---|---|
| `text_start`, `thinking_start` | |
| `text_delta`, `thinking_delta`, `toolcall_delta` | `delta` |
| `toolcall_start` | `id`, `toolName` |
| `text_end`, `thinking_end` | `content`, the whole block |
| `toolcall_end` | `toolCall` |

## Commands

```json
{"id": "1", "type": "prompt", "message": "Hello"}
```

Each command gets one response. `id` is optional and comes back in it:

```json
{"id": "1", "type": "response", "command": "prompt", "success": true, "data": {"disposition": "started"}}
{"type": "response", "command": "set_model", "success": false, "error": "Model not found: a/b"}
```

The response to `prompt` comes when the prompt was accepted. Wait for `agent_settled` to know that the agent is done. End the program by closing its input.

| `type` | Fields | `data` |
|---|---|---|
| `prompt` | `message`, `images`, `streamingBehavior`: `steer` or `followUp`, needed while the agent works | `disposition` |
| `steer`, `follow_up` | `message`, `images` | `disposition` |
| `abort`, `abort_retry`, `abort_bash` | | |
| `clear_queue` | | `steering`, `followUp` |
| `get_state` | | Model, thinking level, whether it works, session, queue modes |
| `get_messages`, `get_last_assistant_text` | | `messages`; `text` |
| `get_available_models` | | `models` |
| `set_model` | `provider`, `modelId` | The model |
| `cycle_model` | | `model`, `thinkingLevel`, `isScoped`, or null |
| `set_thinking_level` | `level` | |
| `cycle_thinking_level`, `get_available_thinking_levels` | | `level`; `levels` |
| `set_steering_mode`, `set_follow_up_mode` | `mode`: `all` or `one-at-a-time` | |
| `compact` | `customInstructions` | The compaction |
| `set_auto_compaction`, `set_auto_retry` | `enabled` | |
| `bash` | `command`, `excludeFromContext` | `output`, `exitCode`, `cancelled`, `truncated`, `fullOutputPath` |
| `new_session` | `parentSession` | `cancelled` |
| `switch_session` | `sessionPath` | `cancelled` |
| `fork` | `entryId` | `cancelled`, `text` |
| `clone` | | `cancelled` |
| `get_fork_messages` | | `messages` with `entryId` and `text` |
| `get_entries` | `since` (an entry id) | `entries`, `leafId` |
| `get_tree` | | `tree`, `leafId` |
| `get_session_stats` | | Counts, `tokens`, `cost`, `contextUsage` |
| `set_session_name` | `name` | |
| `export_html` | `outputPath` | `path` |
| `get_commands` | | `commands` of extensions, prompt templates and skills. Send them as a prompt: `/name args`. |

Images are `{"type": "image", "data": "<base64>", "mimeType": "image/png"}`.

## Dialogs

Extensions can ask the user something:

```json
{"type": "extension_ui_request", "id": "abc", "method": "confirm", "title": "Run this command?", "message": "rm -rf build"}
```

Answer with the same `id`:

```json
{"type": "extension_ui_response", "id": "abc", "confirmed": true}
```

| `method` | Fields | Answer |
|---|---|---|
| `select` | `title`, `options` | `value` |
| `confirm` | `title`, `message` | `confirmed` |
| `input` | `title`, `placeholder`, `secret` | `value` |
| `editor` | `title`, `prefill` | `value` |

`"cancelled": true` works for all. When `timeout` (milliseconds) is over, the request is cancelled by itself. These methods need no answer: `notify` (`message`, `notifyType`), `setStatus` (`statusKey`, `statusText`), `setWidget` (`widgetKey`, `widgetLines`, `widgetPlacement`), `setTitle` (`title`) and `set_editor_text` (`text`).
