using TauSharp.Ai;

namespace TauSharp.Cli;

public sealed class UsageException(string message) : Exception(message);

/// <summary>The parsed command line of a session.</summary>
public sealed class Args
{
    public bool Print, Continue, Resume, NoSession, Help, Version, NoTools, NoBuiltInTools, NoExtensions, NoMcp, NoSkills, NoPrompts, NoThemes, NoContextFiles, Verbose, Offline, ListModels;
    public string? Mode, Provider, Model, ApiKey, Session, SessionId, Fork, SessionDir, AgentDir, Name, SystemPrompt, UseTheme, TuiMode, Export, ExportTo, Search;
    public ThinkingLevel? Thinking;
    public bool? Approve;
    public List<string>? Models, Tools, ExcludeTools;
    public List<string> Extensions = [], Skills = [], Prompts = [], Themes = [], AppendSystemPrompt = [], Files = [];
    /// <summary>Messages. An option of an extension keeps its possible value here until its type is known.</summary>
    public List<string?> Messages = [];
    public Dictionary<string, (string? Inline, int? Next)> Unknown = [];

    public static Args Parse(IReadOnlyList<string> argv)
    {
        var a = new Args(); var i = 0;
        static List<string> List(string s) => s.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        for (; i < argv.Count; i++)
        {
            var arg = argv[i]; string? inline = null;
            if (arg == "--") { a.Messages.AddRange(argv.Skip(i + 1)); break; }
            if (arg.StartsWith('@') && arg.Length > 1) { a.Files.Add(arg[1..]); continue; }
            if (!arg.StartsWith('-') || arg == "-") { a.Messages.Add(arg); continue; }
            if (arg.StartsWith("--") && arg.IndexOf('=') is > 0 and var eq) (arg, inline) = (arg[..eq], arg[(eq + 1)..]);
            string Value() => inline ?? (i + 1 < argv.Count ? argv[++i] : throw new UsageException($"{arg} needs a value"));
            bool Flag() => inline is null ? true : throw new UsageException($"{arg} does not take a value");
            switch (arg)
            {
                case "-p" or "--print": a.Print = Flag(); break;
                case "--mode": a.Mode = Value() is ("text" or "json" or "rpc") and var m ? m : throw new UsageException("--mode must be text, json or rpc"); break;
                case "--provider": a.Provider = Value(); break;
                case "--model": a.Model = Value(); break;
                case "--api-key": a.ApiKey = Value(); break;
                case "--thinking": a.Thinking = ThinkingLevels.TryParse(Value(), out var l) ? l : throw new UsageException("--thinking must be off, minimal, low, medium, high, xhigh or max"); break;
                case "--models": a.Models = List(Value()); break;
                case "--list-models": a.ListModels = true; if (inline is not null || i + 1 < argv.Count && !argv[i + 1].StartsWith('-')) a.Search = Value(); break;
                case "-c" or "--continue": a.Continue = Flag(); break;
                case "-r" or "--resume": a.Resume = Flag(); break;
                case "--session": a.Session = Value(); break;
                case "--session-id": a.SessionId = Value(); break;
                case "--fork": a.Fork = Value(); break;
                case "--session-dir": a.SessionDir = Value(); break;
                case "--agent-dir": a.AgentDir = Value(); break;
                case "--no-session": a.NoSession = Flag(); break;
                case "-n" or "--name": a.Name = Value(); break;
                case "-t" or "--tools":
                    a.Tools = List(Value());
                    var deltas = a.Tools.Count(t => t[0] is '+' or '-');
                    if (deltas > 0 && deltas < a.Tools.Count) throw new UsageException("--tools cannot mix plain names with +name and -name entries");
                    if (deltas > 0 && a.Tools.Any(t => t.Contains('*'))) throw new UsageException("+name and -name entries take exact tool names");
                    break;
                case "-xt" or "--exclude-tools": a.ExcludeTools = List(Value()); break;
                case "-nbt" or "--no-builtin-tools": a.NoBuiltInTools = Flag(); break;
                case "-nt" or "--no-tools": a.NoTools = Flag(); break;
                case "-e" or "--extension": a.Extensions.Add(Value()); break;
                case "-ne" or "--no-extensions": a.NoExtensions = Flag(); break;
                case "--no-mcp": a.NoMcp = Flag(); break;
                case "--skill": a.Skills.Add(Value()); break;
                case "-ns" or "--no-skills": a.NoSkills = Flag(); break;
                case "--prompt-template": a.Prompts.Add(Value()); break;
                case "-np" or "--no-prompt-templates": a.NoPrompts = Flag(); break;
                case "--theme": a.Themes.Add(Value()); break;
                case "--use-theme": a.UseTheme = Value(); break;
                case "--no-themes": a.NoThemes = Flag(); break;
                case "-nc" or "--no-context-files": a.NoContextFiles = Flag(); break;
                case "--system-prompt": a.SystemPrompt = Value(); break;
                case "--append-system-prompt": a.AppendSystemPrompt.Add(Value()); break;
                case "--tui-mode": a.TuiMode = Value() is ("fullscreen" or "regular") and var t ? t : throw new UsageException("--tui-mode must be fullscreen or regular"); break;
                case "--verbose": a.Verbose = Flag(); break;
                case "-a" or "--approve": a.Approve = Flag(); break;
                case "-na" or "--no-approve": a.Approve = !Flag(); break;
                case "--offline": a.Offline = Flag(); break;
                case "--export": a.Export = Value(); if (i + 1 < argv.Count && !argv[i + 1].StartsWith('-')) a.ExportTo = argv[++i]; break;
                case "-h" or "--help": a.Help = true; break;
                case "-v" or "--version": a.Version = true; break;
                default:
                    if (!arg.StartsWith("--")) throw new UsageException($"Unknown option: {arg}");
                    int? next = null;
                    if (inline is null && i + 1 < argv.Count && !argv[i + 1].StartsWith('-') && !argv[i + 1].StartsWith('@')) { a.Messages.Add(argv[++i]); next = a.Messages.Count - 1; }
                    a.Unknown[arg[2..]] = (inline, next);
                    break;
            }
        }
        a.Check();
        return a;
    }

    void Check()
    {
        void Exclusive(string x, bool on, params (string Name, bool On)[] others) { if (on) foreach (var o in others) if (o.On) throw new UsageException($"{x} cannot be combined with {o.Name}"); }
        Exclusive("--fork", Fork is not null, ("--session", Session is not null), ("--continue", Continue), ("--resume", Resume), ("--no-session", NoSession));
        Exclusive("--session-id", SessionId is not null, ("--session", Session is not null), ("--continue", Continue), ("--resume", Resume));
        if (Provider is not null && Model is null && !ListModels) throw new UsageException("--provider needs --model");
        if (ApiKey is not null && Model is null && Models is null) throw new UsageException("--api-key needs a model from --model or --models");
        if (Mode == "rpc" && Files.Count > 0) throw new UsageException("@file arguments are not supported in RPC mode");
    }

    public const string Usage = """
        Usage: tausharp [options] [--] [@files...] [messages...]
               tausharp <command> [options]

        Commands:
          install <source> [-l]      Install a package (nuget:, npm:, git: or a path)
          remove <source> [-l]       Remove a package
          update [source|self|--extensions|--models|--all]
                                     Update TauSharp, packages or model lists
          list                       List configured packages
          config [-l]                Turn extensions, skills, prompts and themes on or off
          auth login|logout <provider>, auth check|print-api-key|print-bearer-token
                                     Manage credentials
        {commands}
        Input and output:
          -p, --print                Run the prompts, print the answer and exit
          --mode <text|json|rpc>     Output format; rpc takes commands from stdin
          --export <file> [output]   Convert a session file to HTML, or Markdown for a .md file, and exit

        Models:
          --model <pattern>          Model id or name, provider/id, optionally with :<thinking>
          --provider <name>          Look up --model only at this provider
          --api-key <key>            Use this key without storing it
          --thinking <level>         off, minimal, low, medium, high, xhigh or max
          --models <patterns>        Comma-separated models for switching
          --list-models [search]     List available models and exit

        Sessions:
          -c, --continue             Continue the most recent session here
          -r, --resume               Choose a session to resume
          --session <path|id>        Open a session
          --session-id <id>          Open the session with this id, or create it
          --fork <path|id>           Copy a session into a new one
          --session-dir <dir>        Where sessions are stored
          --no-session               Do not store the session
          -n, --name <name>          Name the session

        Tools:
          -t, --tools <list>         Only these tools, or +name and -name changes
          -xt, --exclude-tools <list>  Never these tools; * matches anything
          -nbt, --no-builtin-tools   Leave out the default built-in tools
          -nt, --no-tools            No tools at all

        Resources:
          -e, --extension <source>   Load an extension: file, directory, package or builtin:<name>
          -ne, --no-extensions       Only load extensions given with -e
          --no-mcp                   Turn MCP support off
          --skill, --prompt-template, --theme <path>
                                     Load a skill, prompt template or theme
          -ns, -np, --no-themes      Do not look for skills, prompt templates or themes
          --use-theme <name>         Theme for this run
          -nc, --no-context-files    Ignore AGENTS.md and CLAUDE.md

        Other:
          --system-prompt <text|file>, --append-system-prompt <text|file>
          --agent-dir <dir>          Configuration directory instead of ~/.tausharp/agent
          --tui-mode <fullscreen|regular>
          -a, --approve              Trust this project for this run
          -na, --no-approve          Ignore settings and extensions of this project
          --offline                  No network access except to models
          --verbose                  Show more at startup
          -h, --help                 Show this help
          -v, --version              Show the version
        {flags}
        """;
}
