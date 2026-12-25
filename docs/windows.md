# Windows

TauSharp runs as a normal Windows program or inside WSL.

## Shell

The `bash` tool and `!` commands need Bash. [Git for Windows](https://git-scm.com/download/win) has one. TauSharp looks for it in the settings (`shellPath`), in the usual folders of Git for Windows, next to the `git.exe` on `PATH`, and then for any `bash.exe` on `PATH`.

To let the agent use PowerShell in place of Bash, put this in `~/.tausharp/agent/settings.json`:

```json
{ "defaultTools": ["-bash", "+powershell"] }
```

Use `["+powershell"]` to offer both. PowerShell 7 is preferred to Windows PowerShell. In JSON, write each backslash of a path twice: `"C:\\tools\\bash.exe"`.

## Terminal

Use [Windows Terminal](https://aka.ms/terminal). The older console window has drawing errors that TauSharp cannot avoid.

Windows Terminal keeps some keys for itself. TauSharp therefore uses `alt+v` for images, `ctrl+q` for queued messages, `alt+q` to get them back and `alt+p` for the previous model. For `shift+enter`, add this action to the settings of Windows Terminal, or use `ctrl+j`:

```json
{ "command": { "action": "sendInput", "input": "\u001b[13;2u" }, "keys": "shift+enter" }
```
