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

In the desktop app, **Settings > MCP servers** does this for you, see [below](#in-the-desktop-app). Or from the shell:

```sh
tausharp mcp add files -- npx -y @modelcontextprotocol/server-filesystem .
tausharp mcp add docs --url https://example.com/mcp
tausharp mcp login docs
tausharp mcp list
```

In a session in the terminal, `/mcp` shows the servers. There you can turn them on and off, connect again, sign in, and choose how the model reaches their tools.

## In the desktop app

**Settings > MCP servers**, or `/mcp` in a session, lists the servers for all folders and those of the folders in the sidebar. The app connects to each one briefly to see whether it works. Click a server for its command or address, the full error, its tools and its buttons.

- **Add server** takes a program with its command line, a web address, or JSON. Under **Paste JSON**, paste the part with `mcpServers` from the instructions of a server; several servers at once are fine.
- **Sign in** appears next to a server that asks for it, and opens your browser.
- The switch of a server turns it off without removing it, and the switch of a tool hides that tool from the agent. For a server that a folder's file changes, the row under that folder switches it there only.
- **Edit** keeps settings that the form does not show, such as `timeout` and `oauth`. Change those in the file.

Servers of a folder start only when you trust it. New sessions use the servers as they are now; for open ones, press **Reload sessions** at the top. `/mcp login`, `/mcp logout` and `/mcp reconnect` with a server's name act on the session where you type them.

## Tools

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
