# Windows

TauSharp runs as a normal Windows program or inside WSL.

## Installer

`tausharp-<version>-win-x64-setup.exe` in the [releases](https://github.com/Berezhnyk/TauSharp/releases) installs the desktop app and the `tausharp` command, also called `tau`, for your user, without administrator rights. For Windows on Arm there is `win-arm64-setup.exe`.

The installer is not signed yet, so Windows may say that it protected your PC. Choose **More info** and **Run anyway**.

- TauSharp goes to `%LOCALAPPDATA%\Programs\TauSharp` and into the start menu. The installer can also put `tau` and `tausharp` on your `PATH`, which new terminals then know, and create a desktop shortcut.
- Later versions install [from the app](desktop.md#updates) or with `tausharp update`. Running a newer installer works too. Close TauSharp first, also in terminals.
- If you used the zip archive before, the installed app has the same sessions, settings and sign-ins, because they are in `.tausharp` in your user folder. You can delete the unpacked folder.
- Remove TauSharp in the Windows settings under **Apps**. Your `.tausharp` folder stays.

`/VERYSILENT` installs without a window, and `/DIR="C:\path"` chooses another folder. It must be one that you may write to, or the app cannot update itself.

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
