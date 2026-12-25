# Models

`/login` signs in, `/model` chooses a model, `/thinking` sets how much it thinks, and `tausharp --list-models` prints what is available.

Credentials come from the first of these that exists: `--api-key`, `/login` (stored in `auth.json`, readable only by you), `apiKey` in `models.json`, environment variables.

## Providers

| Id | Name | Environment variable |
|---|---|---|
| `openrouter` | OpenRouter | `OPENROUTER_API_KEY` |
| `anthropic` | Anthropic | `ANTHROPIC_API_KEY` |
| `openai` | OpenAI | `OPENAI_API_KEY` |
| `openai-codex` | OpenAI Codex | only with your own client id, see below |
| `azure` | Azure | `AZURE_OPENAI_API_KEY`, `AZURE_OPENAI_BASE_URL` |
| `amazon-bedrock` | Amazon Bedrock | AWS credentials, or `AWS_BEARER_TOKEN_BEDROCK` |
| `google-vertex` | Google Vertex AI | `GOOGLE_CLOUD_API_KEY`, or Google Cloud default credentials with `GOOGLE_CLOUD_PROJECT` and `GOOGLE_CLOUD_LOCATION` |
| `github-copilot` | GitHub Copilot | `COPILOT_GITHUB_TOKEN` |
| `cloudflare-ai-gateway` | Cloudflare AI Gateway | `CLOUDFLARE_API_KEY`, `CLOUDFLARE_ACCOUNT_ID`, `CLOUDFLARE_GATEWAY_ID` |
| `cloudflare-workers-ai` | Cloudflare Workers AI | `CLOUDFLARE_API_KEY`, `CLOUDFLARE_ACCOUNT_ID` |
| `opencode` | OpenCode Zen | `OPENCODE_API_KEY` |
| `opencode-go` | OpenCode Go | `OPENCODE_API_KEY` |
| `ant-ling` | Ant Ling | `ANT_LING_API_KEY` |
| `baseten` | Baseten | `BASETEN_API_KEY` |
| `cerebras` | Cerebras | `CEREBRAS_API_KEY` |
| `deepseek` | DeepSeek | `DEEPSEEK_API_KEY` |
| `fireworks` | Fireworks | `FIREWORKS_API_KEY` |
| `google` | Google | `GEMINI_API_KEY` |
| `groq` | Groq | `GROQ_API_KEY` |
| `huggingface` | Hugging Face | `HF_TOKEN` |
| `kimi-coding` | Kimi For Coding | `KIMI_API_KEY` |
| `meta` | Meta | `META_API_KEY` |
| `minimax-cn` | MiniMax CN | `MINIMAX_CN_API_KEY` |
| `minimax` | MiniMax | `MINIMAX_API_KEY` |
| `mistral` | Mistral | `MISTRAL_API_KEY` |
| `moonshotai-cn` | Moonshot AI CN | `MOONSHOT_API_KEY` |
| `moonshotai` | Moonshot AI | `MOONSHOT_API_KEY` |
| `nvidia` | NVIDIA | `NVIDIA_API_KEY` |
| `qwen-token-plan-cn` | Qwen Token Plan Team CN | `QWEN_TOKEN_PLAN_TEAM_CN_API_KEY`, `QWEN_TOKEN_PLAN_CN_API_KEY` |
| `qwen-token-plan-individual-cn` | Qwen Token Plan Individual CN | `QWEN_TOKEN_PLAN_INDIVIDUAL_CN_API_KEY`, `QWEN_TOKEN_PLAN_CN_API_KEY` |
| `qwen-token-plan-individual` | Qwen Token Plan Individual | `QWEN_TOKEN_PLAN_INDIVIDUAL_API_KEY`, `QWEN_TOKEN_PLAN_API_KEY` |
| `qwen-token-plan` | Qwen Token Plan Team | `QWEN_TOKEN_PLAN_TEAM_API_KEY`, `QWEN_TOKEN_PLAN_API_KEY` |
| `together` | Together | `TOGETHER_API_KEY` |
| `typesafe` | TypeSafe | `TYPESAFE_API_KEY` |
| `vercel-ai-gateway` | Vercel AI Gateway | `AI_GATEWAY_API_KEY` |
| `xai` | xAI | `XAI_API_KEY` |
| `xiaomi-token-plan-ams` | Xiaomi Token Plan AMS | `XIAOMI_TOKEN_PLAN_AMS_API_KEY` |
| `xiaomi-token-plan-cn` | Xiaomi Token Plan CN | `XIAOMI_TOKEN_PLAN_CN_API_KEY` |
| `xiaomi-token-plan-sgp` | Xiaomi Token Plan SGP | `XIAOMI_TOKEN_PLAN_SGP_API_KEY` |
| `xiaomi` | Xiaomi | `XIAOMI_API_KEY` |
| `zai-coding-cn` | Z.AI Coding CN | `ZAI_CODING_CN_API_KEY` |
| `zai` | Z.AI | `ZAI_API_KEY` |

Models on your own computer: [LM Studio, Ollama and other local servers](local-models.md), [llama.cpp](llama-cpp.md).

You can sign in with an account at OpenRouter and OpenAI (ChatGPT). Other account logins of pi use client ids that belong to other programs, so TauSharp does not contain them. If a provider has given you a client id, configure it:

```json
{
  "providers": {
    "github-copilot": {
      "oauth": { "clientId": "...", "deviceUrl": "https://...", "tokenUrl": "https://...", "scope": "..." }
    }
  }
}
```

Use `authorizeUrl` in place of `deviceUrl` for logins that return to the browser; `redirectPort`, `redirectPath`, `params` and `clientSecret` are optional.

## `models.json`

`~/.tausharp/agent/models.json` adds providers and changes existing ones. `/model` and `/reload` read it again. The format is the same as pi's.

LM Studio, Ollama and other local servers need no entry here: connect them with `/login`. See [Local models](local-models.md). A further server:

```json
{
  "providers": {
    "my-server": {
      "baseUrl": "http://192.168.1.20:8000/v1",
      "api": "openai-completions",
      "models": [{ "id": "qwen3-coder", "contextWindow": 128000 }]
    }
  }
}
```

For llama.cpp, `/llama` finds, loads and downloads models itself. See [llama.cpp](llama-cpp.md).

A proxy for a provider that exists already, and a changed model:

```json
{
  "providers": {
    "anthropic": { "baseUrl": "https://proxy.example.com", "headers": { "X-Team": "$TEAM" } },
    "openai": { "modelOverrides": { "gpt-5": { "contextWindow": 200000 } } }
  }
}
```

Keys and headers can be literal, contain `$NAME` or `${NAME}`, or be the output of `!command`. `$$` and `$!` stand for the characters themselves.

### Provider

| Field | Meaning |
|---|---|
| `name` | Shown in lists |
| `baseUrl` | Also for the provider's existing models |
| `api` | `openai-completions`, `openai-responses`, `azure-openai-responses`, `openai-codex-responses`, `anthropic-messages`, `google-generative-ai`, `google-vertex`, `mistral-conversations` or `bedrock-converse-stream`, or one from an extension |
| `apiKey` | Leave it out for a server without a key |
| `authHeader` | `true` sends the key as `Authorization: Bearer` |
| `headers`, `compat`, `oauth` | |
| `models` | Added; replaces a model with the same id |
| `modelOverrides`, `imageModelOverrides`, `classifierModelOverrides` | Changes to existing models by id |

### Model

| Field | Default | Meaning |
|---|---|---|
| `id` | required | Sent to the provider |
| `type` | `"chat"` | `image` and `classifier` models are for extensions and codemode |
| `name`, `api`, `baseUrl`, `headers`, `compat` | from the provider | |
| `input` | `["text"]` | Add `"image"` for models that see images |
| `contextWindow`, `maxTokens` | `128000`, `16384` | |
| `cost` | 0 | `input`, `output`, `cacheRead`, `cacheWrite` in dollars per million tokens; `tiers` with `inputTokensAbove` for long requests |
| `reasoning` | `false` | The model can think |
| `thinkingLevelMap` | | What to send for a level; `null` hides it. `xhigh` and `max` are only offered when listed. |
| `samplingParams`, `samplingParamsByThinkingLevel` | | Added to the request, for OpenAI-compatible APIs |
| `promptCache` | | `short` and `long`: how many seconds the provider keeps a cache. Needed for cache warming. |
| `inputLimits.images.resize` | | `maxWidth`, `maxHeight`, `maxBytes`, `jpegQuality` |

### `compat`

For servers that are not quite like the original. The field names are those of pi's [models configuration](https://github.com/earendil-works/pi/blob/main/packages/coding-agent/docs/models-configuration.md#compatibility). The most useful ones for `openai-completions`:

| Field | Meaning |
|---|---|
| `supportsDeveloperRole` | `false` sends the system prompt with the role `system` |
| `supportsReasoningEffort` | |
| `supportsUsageInStreaming` | `false` leaves out `stream_options` |
| `maxTokensField` | `max_tokens` or `max_completion_tokens` |
| `thinkingFormat` | `openai`, `openrouter`, `deepseek`, `together`, `zai`, `qwen`, `chat-template` and others |

## Use decision models

Decision models, such as TypeSafe's Jev, do not chat. They answer typed questions about JSON: a choice, yes or no, or a score, with probabilities. They are not in `/model`. The model reaches them from [codemode](codemode.md) scripts, and extensions with `ctx.Models.ClassifyAsync`. In `models.json` they have `"type": "classifier"` and an `api` of `typesafe-system-one`, `cloudflare-workers-ai-system-one` or `openai-decisions`.

## Use image models

Image models, such as those of OpenRouter, make images from text and other images. They are reached in the same way, with `ctx.Models.GenerateImagesAsync` in extensions. In `models.json` they have `"type": "image"` and an `api` of `openrouter-images` or `openrouter-chat-images`.

## New protocols

An extension can add providers with their own protocol, login or model list, and models that pick another model for each request. See [Extensions](extensions.md#models).
