# TauSharp

A coding agent for the terminal and the desktop, written in C# for .NET 11. It is a port of [pi](https://github.com/earendil-works/pi): the same agent loop, tools, session files and modes, with extensions written in C#.

TauSharp is open source, under the [Apache License 2.0](LICENSE), and has **no telemetry**: it collects no usage data and no crash reports, and there is no TauSharp account or server. If telemetry is ever added, it will be off by default. The [privacy policy](docs/privacy.md) says what TauSharp contacts, such as GitHub to look for a new version.

<p align="center"><img src="docs/media/desktop.gif" alt="The desktop app: an agent finds and fixes a rounding error, shows its steps and the change, and another session asks a question"></p>

<p align="center">
  <img src="docs/media/terminal.gif" width="66%" alt="The terminal: an agent reads a file, edits it, runs the tests and explains the change">
  &nbsp;
  <img src="docs/media/phone.gif" width="29%" alt="The phone app: answering questions of agents and looking at the threads of a project">
</p>

<p align="center"><sub>The desktop app, the terminal and the phone app. The answers in these recordings are scripted.</sub></p>

## Install

On Windows, run `tausharp-<version>-win-x64-setup.exe` from the [releases](https://github.com/Berezhnyk/TauSharp/releases). On a Mac, open `tausharp-<version>-osx-arm64.dmg`, or `osx-x64.dmg` for an Intel processor, and drag TauSharp to Applications. For Linux there are archives. The [quickstart](docs/quickstart.md) goes on from there.

The app for iPhone and Android connects to the desktop app, so that you can follow and answer your agents from the phone. For iPhone and iPad, get it from the [App Store](https://apps.apple.com/app/id6852453231). It is not in Google Play yet: on an Android phone, install `tausharp-<version>-android.apk` from the [release](https://github.com/Berezhnyk/TauSharp/releases). [How to install the phone app](docs/phone.md)

## Build and run

You need the [.NET 11 SDK](https://dotnet.microsoft.com/download).

```sh
dotnet build TauSharp.slnx
dotnet run --project src/TauSharp.Cli -- auth login anthropic
dotnet run --project src/TauSharp.Cli -- --print "Summarize this repository"
```

The desktop app uses the same sessions, settings and sign-ins as the terminal:

```sh
dotnet run --project src/TauSharp.Desktop -- path/to/folder
```

The .NET SDK and Avalonia send usage data to their makers while you build. That is not part of TauSharp, and the finished programs don't do it. To turn it off, set `DOTNET_CLI_TELEMETRY_OPTOUT=1` and `AVALONIA_TELEMETRY_OPTOUT=1`.

`dotnet test --solution TauSharp.slnx` runs the tests. `eng/test.sh` runs one part of them.

The [documentation](docs/README.md) starts with a [quickstart](docs/quickstart.md). There are [examples](examples/README.md) of extensions and of programs that use the libraries.

## Layout

| Project | Contents |
|---|---|
| `TauSharp.Ai` | Model providers, streaming, sign-in, model catalog |
| `TauSharp.Agent` | Agent loop and tool contract |
| `TauSharp.Tui` | Terminal interface library |
| `TauSharp.Extensibility` | Everything an extension can use |
| `TauSharp.CodingAgent` | Sessions, built-in tools, settings, extension host, JSON and RPC modes |
| `TauSharp.Extensions.*` | Built-in extensions: codemode, tool search, local models, llama.cpp, MCP, projects, computer use |
| `TauSharp.Hosting` | Puts agent and extensions together for applications |
| `TauSharp.Cli` | The `tausharp` command, also called `tau` |
| `TauSharp.Desktop` | The `tausharp-desktop` app |
| `TauSharp.Mobile`, `TauSharp.Mobile.iOS`, `TauSharp.Mobile.Android` | The [app for iPhone and Android](docs/phone.md) |
| `TauSharp.Remote` | The encrypted connection between the phone and the desktop app |
| `TauSharp.Ui` | The look that both apps share |

The desktop app is built with [Avalonia](https://avaloniaui.net), all in C# and XAML. `Hosting/` adapts the agent core, `ViewModels/` and `Views/` are the window, and `Theme/Tokens.axaml` in `TauSharp.Ui` holds the design tokens. Its tests drive the real window with a scripted model; set `TAUSHARP_SHOTS` to a folder and they save screenshots there.

## Extensions

Put a `.cs` file or a directory with a built `.dll` in `~/.tausharp/agent/extensions/`:

```csharp
using TauSharp.Extensibility;

public class Hello : IExtension
{
    public Task InitializeAsync(IExtensionApi tau)
    {
        tau.RegisterCommand("hello", new() { Description = "Say hello", Handler = (args, ctx) => { ctx.UI.Notify("Hello " + args); return Task.CompletedTask; } });
        return Task.CompletedTask;
    }
}
```

[Extensions](docs/extensions.md) describes everything they can do.

## License

TauSharp is licensed under the [Apache License 2.0](LICENSE). If you distribute a fork or a program built on it, include the license and the credits in [NOTICE](NOTICE), and say which files you changed.

Parts that come from pi stay under [pi's MIT license](LICENSE-pi.txt). [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) lists the other projects.
