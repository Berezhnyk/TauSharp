# MCP

TauSharp connects to [Model Context Protocol](https://modelcontextprotocol.io) servers over stdio and streamable HTTP. They are listed in `~/.tausharp/agent/mcp.json`, and in `.tausharp/mcp.json` of a trusted project:

```json
{
  "mcpServers": {
    "files": { "command": "npx", "args": ["-y", "@modelcontextprotocol/server-filesystem", "."] },
    "docs": { "url": "https://example.com/mcp", "headers": { "Authorization": "Bearer ${DOCS_TOKEN}" } }
  }
}
```

Or from the shell:

```sh
tausharp mcp add files -- npx -y @modelcontextprotocol/server-filesystem .
tausharp mcp add docs --url https://example.com/mcp
tausharp mcp login docs
tausharp mcp list
```

In a session, `/mcp` shows the servers. There you can turn them on and off, connect again, sign in, and choose how the model reaches their tools.

Tools are named `mcp__<server>__<tool>`. The field `exposure` of a server, or `toolExposure` for single tools, takes one of these:

| Value | |
|---|---|
| `codemode` | Default. The model calls them from [scripts](codemode.md), and their descriptions do not fill the context. |
| `deferred` | The model finds them with `tool_search` |
| `direct` | Always declared to the model |
| `hidden` | Not available |

`--no-mcp` turns MCP off for one run. Servers in a project's file run programs on your computer, so they need [trust](security.md#project-trust).

## Differences from pi

Sign-in uses dynamic client registration or a client id that you configure, because pi's hosted client metadata is for pi only. `/mcp` uses menus.
