# LM Studio, Ollama and other local servers

TauSharp works with models that run on your own computer or network:

| Provider | Id | Usual address | Variables |
|---|---|---|---|
| LM Studio | `lm-studio` | `http://127.0.0.1:1234` | `LM_STUDIO_BASE_URL`, `LM_API_TOKEN` |
| Ollama | `ollama` | `http://127.0.0.1:11434`, or what `OLLAMA_HOST` says | `OLLAMA_BASE_URL`, `OLLAMA_API_KEY` |
| Any server with the OpenAI protocol, such as vLLM, SGLang, Jan or KoboldCpp | `openai-compatible` | none | `OPENAI_COMPATIBLE_BASE_URL`, `OPENAI_COMPATIBLE_API_KEY` |

For llama.cpp's router see [llama.cpp](llama-cpp.md).

## Connect

1. Start the server. In LM Studio, turn it on on the Developer page or run `lms server start`. Ollama runs as soon as its app is open.
2. Type `/login`, choose **Connect a local server** and then the server. `/login lm-studio` goes there directly.
3. Press enter to accept the address, or type another one. Leave the key empty unless the server wants one.
4. Choose a model with `/model`.

The model list is read again whenever TauSharp starts. It is stored, so that the models are there while the server is still starting. If you only set the variables, start the terminal interface or the desktop app once before you use `--print`, which does not load model lists.

Only chat models are listed. *loaded* marks models that are in memory; others load on the first message, which can take a while. *no tools* marks models that Ollama cannot give tools to. They can chat but not work on files. *cloud* marks Ollama models that do not run on your computer.

## Context size

Give models a context of at least 32768 tokens. The instructions and tools alone take several thousand, and the default of LM Studio and Ollama is often 4096.

- **LM Studio**: set the context length when you load the model, or in the model's default settings.
- **Ollama**: raise the context length in the app's settings, or start it with `OLLAMA_CONTEXT_LENGTH=32768 ollama serve`. Ollama silently drops the start of a conversation that does not fit.

The servers tell the real size only once a model is loaded. Until then TauSharp counts with 32768 tokens, or less if the model supports less. After the first answer it takes the real size, and warns when that is under 16384.

A server with the OpenAI protocol may not tell the size at all. Set it in [`models.json`](models.md#modelsjson) then, and also whether a model sees images:

```json
{
  "providers": {
    "openai-compatible": {
      "modelOverrides": { "my-model": { "contextWindow": 65536, "input": ["text", "image"] } }
    }
  }
}
```

For more than one such server, add each as a provider of its own in `models.json`.

## Thinking

LM Studio (0.4.8 or later) and Ollama say how a model can think, and `/thinking` offers just that. Models that can only turn thinking on and off have the levels off and medium.

## If it does not work

- **"does not answer"**: the server is off or has another address. For LM Studio, open `http://127.0.0.1:1234/v1/models` in a browser to check.
- **"wants an API key"**: LM Studio asks for one when authentication is on. Create a token there and connect again.
- **Server on another computer**: it must accept connections from the network. In LM Studio turn on "Serve on Local Network"; for Ollama set `OLLAMA_HOST=0.0.0.0` on that computer. Anyone in the network can then use it, unless it wants a key.

To remove these providers, turn off `local-models` in `tausharp config`.
