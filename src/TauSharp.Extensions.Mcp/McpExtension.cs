using System.Text.Json.Nodes;
using TauSharp.Agent;
using TauSharp.Ai;
using TauSharp.Extensibility;
using TauSharp.Mcp;

namespace TauSharp.Extensions.Mcp;

/// <summary>
/// TauSharp's MCP client. Connects the servers of <c>mcp.json</c> and of other extensions, and adds <c>/mcp</c> and
/// <c>tausharp mcp</c>. This class only translates between the extension API and <see cref="McpSession"/>.
/// </summary>
public sealed class McpExtension : IExtension, ICliCommandProvider
{
    private McpSession? session;

    public Task InitializeAsync(IExtensionApi tau)
    {
        Host? host = null;
        tau.On<SessionStartEvent>(async (_, context) =>
        {
            host = new Host(tau, context.Models);
            session = new McpSession(host, new McpSessionOptions { App = new McpApp(context.AgentDir), OpenUrl = url => context.UI.OpenUrl(url.AbsoluteUri) });
            await session.StartSessionAsync(context.Cwd, context.IsProjectTrusted, new Ui(context)).ConfigureAwait(false);
        });
        tau.On<SessionShutdownEvent>(async (_, _) =>
        {
            if (session is { } ending) await ending.DisposeAsync().ConfigureAwait(false);
        });
        tau.On<McpServersChangeEvent>((_, context) => session?.ServersChangedAsync(new Ui(context)) ?? Task.CompletedTask);
        tau.On<TurnStartEvent>((_, context) => session?.TurnStartAsync(new Ui(context), context.Signal) ?? Task.CompletedTask);
        tau.On<ToolCallEvent>((call, context) => session?.BeforeToolCallAsync(call.ToolName, call.Input, context.Signal) ?? Task.CompletedTask);
        tau.On<BeforeAgentStartEvent>(async (start, context) =>
        {
            if (session is null) return;
            var sections = start.SystemPrompt.Sections;
            // Codemode's own section lists the namespaces it can reach, as they were before the wait below.
            var listed = !sections.ContainsKey("codemode") ? null : tau.GetAllTools()
                .Where(tool => tool.Definition.Exposure is ToolExposure.Codemode or ToolExposure.Deferred && tool.Definition.Namespace is not null)
                .Select(tool => tool.Definition.Namespace!.Name).Concat(tau.GetPendingNamespaces().Select(pending => pending.Namespace.Name)).ToHashSet();
            if (await session.BeforePromptAsync(new Ui(context), listed, context.Signal).ConfigureAwait(false) is { } section) sections[McpPrompt.Section] = section;
            else sections.Remove(McpPrompt.Section);
        });
        tau.RegisterCommand("mcp", new CommandDefinition
        {
            Description = McpSession.CommandDescription,
            ArgumentHint = "[login|logout|reconnect] [server]",
            Handler = (arguments, context) => session?.RunCommandAsync(arguments, new Ui(context)) ?? Task.CompletedTask,
            Complete = (prefix, _) => Task.FromResult<IReadOnlyList<CommandCompletion>>(
                [.. (session?.Complete(prefix) ?? []).Select(choice => new CommandCompletion(choice.Value, choice.Label, choice.Description))]),
        });
        return Task.CompletedTask;
    }

    public IEnumerable<CliCommand> GetCliCommands() =>
    [
        new("mcp", "Add, remove and check MCP servers, and sign in to them", (arguments, context, cancellationToken) => new McpCli(new McpCliOptions
        {
            App = new McpApp(context.AgentDir),
            Cwd = context.Cwd,
            ProjectTrusted = context.IsProjectTrusted,
            ProviderToken = context.GetApiKeyAsync,
            Output = context.Out,
            Error = context.Error,
            ReadLine = context.IsInteractive ? token => Task.Run(Console.In.ReadLine, token).WaitAsync(token) : null,
        }).RunAsync(arguments, cancellationToken)),
    ];

    private sealed class Host(IExtensionApi tau, IModelView models) : IMcpHost
    {
        private static readonly Func<JsonObject, IReadOnlyList<string>?> ReachesAll = _ => null;
        /// <summary>Scripts wait for the namespaces they use, through <see cref="RegisterPendingNamespace"/>.</summary>
        private static readonly Func<JsonObject, IReadOnlyList<string>?> ReachesNoneAhead = _ => [];

        public void RegisterTool(McpTool tool) => tau.RegisterTool(new ToolDefinition
        {
            Name = tool.Name,
            Label = tool.Label,
            Description = tool.Description,
            Parameters = (JsonObject)tool.Parameters.DeepClone(),
            OutputSchema = (JsonObject)tool.OutputSchema.DeepClone(),
            // Codemode and tool search both reach deferred tools; which of them is active depends on the exposure.
            Exposure = tool switch
            {
                { Exposure: McpExposure.Direct } => ToolExposure.Direct,
                { Exposure: McpExposure.Hidden } => ToolExposure.Hidden,
                { Declarable: false } => ToolExposure.Codemode,
                _ => ToolExposure.Deferred,
            },
            Namespace = tool.Namespace is { } space ? new ToolNamespace(space.Name, space.Description, space.Instructions, space.Aliases) : null,
            Annotations = tool.Annotations is { } hints ? new ToolAnnotations(hints.ReadOnly, hints.Destructive, hints.Idempotent, hints.OpenWorld) : null,
            Execute = async (call, _, cancellationToken) =>
            {
                var result = await tool.ExecuteAsync(call.Arguments, line => call.OnUpdate(ToolResult.Text(line)), cancellationToken).ConfigureAwait(false);
                var details = new JsonObject { ["server"] = result.Server, ["tool"] = result.Tool };
                if (result.FullOutputPath is { } path) details["fullOutputPath"] = path;
                return new ToolResult
                {
                    Content = [.. result.Content.Select(content => (ContentBlock)(content switch
                    {
                        McpImage image => new ImageContent(image.Data, image.MimeType),
                        McpText text => new TextContent(text.Text),
                        _ => throw new InvalidOperationException($"Unknown content {content}"),
                    }))],
                    Details = details,
                    StructuredContent = result.Structured,
                    IsError = result.IsError,
                };
            },
        });

        public IReadOnlyList<McpHostTool> GetTools() => [.. tau.GetAllTools().Select(tool => new McpHostTool(
            tool.Definition.Name, !tool.Definition.ReachesTools ? null : tool.Definition.Name == "codemode" ? ReachesNoneAhead : ReachesAll))];

        public IReadOnlyList<string> GetActiveTools() => tau.GetActiveTools();
        public void SetActiveTools(IReadOnlyList<string> names) => tau.SetActiveTools(names);
        public void RegisterPendingNamespace(McpNamespace pending, Task ready) =>
            tau.RegisterPendingNamespace(new ToolNamespace(pending.Name, pending.Description, pending.Instructions, pending.Aliases), ready);
        public IReadOnlyList<McpRegisteredServer> GetRegisteredServers() => [.. tau.GetMcpServers().Select(server => new McpRegisteredServer(server.Name, server.Config, server.Extension ?? "an extension"))];
        public Task<string?> GetProviderTokenAsync(string provider, CancellationToken cancellationToken) => models.GetApiKeyAsync(provider, cancellationToken);
    }

    private sealed class Ui(IExtensionContext context) : IMcpUi
    {
        public bool IsInteractive => context.HasUI;

        public void Notify(string message, McpNoticeLevel level) => context.UI.Notify(message, level switch
        {
            McpNoticeLevel.Error => NotifyLevel.Error,
            McpNoticeLevel.Warning => NotifyLevel.Warning,
            _ => NotifyLevel.Info,
        });

        public async Task<McpChoice?> SelectAsync(string title, IReadOnlyList<McpChoice> choices, CancellationToken cancellationToken)
        {
            var labels = choices.Select(choice => string.IsNullOrEmpty(choice.Description) ? choice.Label : $"{choice.Label}  {choice.Description}").ToList();
            var picked = await context.UI.SelectAsync(title, labels, new DialogOptions(Cancel: cancellationToken)).ConfigureAwait(false);
            return picked is null ? null : choices.ElementAtOrDefault(labels.IndexOf(picked));
        }

        public Task<string?> InputAsync(string title, string placeholder, CancellationToken cancellationToken) =>
            context.UI.InputAsync(title, placeholder, new DialogOptions(Cancel: cancellationToken));
    }
}
