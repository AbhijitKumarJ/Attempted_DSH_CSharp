using System.Text;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Session.Persistence;

namespace Dsh.Workspace;

public sealed class WorkspaceRegistryPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-workspace";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Provide(WorkspaceKeys.Workspaces, new WorkspaceRegistry());
        return ValueTask.CompletedTask;
    }
}

public sealed class SessionTitlePlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-session-title";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Provide(WorkspaceKeys.Titles, new SessionTitleService());
        return ValueTask.CompletedTask;
    }
}

public sealed class SessionQueryPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-session-query";
    public IReadOnlyList<string> Inject => ["sessionPersistence", "workspaceRegistry", "sessionTitle"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var service = new SessionQueryService(
            ctx.Get(PersistenceKeys.SessionPersistence),
            ctx.Get(WorkspaceKeys.Workspaces),
            ctx.Get(WorkspaceKeys.Titles));
        ctx.Provide(WorkspaceKeys.Query, service);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Surfaces a followed workspace environment's additional directories in model context
/// without interpolation or persistent transcript pollution.
/// </summary>
public sealed class SessionEnvironmentPlugin : IPlugin
{
    public const string ContextId = "session-environment:directories";

    public string Name => "@deepseek-ai/dsh-session-environment";
    public IReadOnlyList<string> Inject => ["systemPrompt", "workspaceRegistry"];

    public static string FormatAdditionalDirectories(IReadOnlyList<string> directories)
    {
        if (directories.Count == 0)
            return string.Empty;
        return "Additional writable environment directories:\n" + string.Join('\n', directories.Select(d => $"- {d}"));
    }

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var ws = ctx.Get(WorkspaceKeys.Workspaces);
        var prompt = ctx.Get(SystemPromptKeys.SystemPrompt);

        var gate = new Lock();
        var handles = new Dictionary<string, EffectHandle>(StringComparer.Ordinal);

        ctx.On<IAgent, object?>(
            AgentKeys.Created,
            agent =>
            {
                var wsId = ws.WorkspaceOfSession(agent.Session.Id);
                var dirs = wsId is null ? [] : ws.Get(wsId)?.AdditionalDirectories ?? [];
                var text = FormatAdditionalDirectories(dirs);
                if (string.IsNullOrEmpty(text))
                    return ValueTask.FromResult<object?>(null);

                EffectHandle? prev = null;
                lock (gate)
                {
                    if (agent.Context.Fiber.State == FiberState.Active
                        && agent.Context.TryGet(SystemPromptKeys.SystemPrompt, out var scoped))
                    {
                        if (handles.TryGetValue(agent.Session.Id, out prev))
                            handles.Remove(agent.Session.Id);
                        handles[agent.Session.Id] = scoped.RegisterContextSection(new ContextSection(
                            Id: ContextId,
                            Content: text,
                            Priority: 5,
                            Required: false,
                            Interpolate: false));
                    }
                }
                if (prev is not null)
                    prev.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return ValueTask.FromResult<object?>(null);
            },
            new EventOptions(Global: true));

        ctx.On<AgentDisposedPayload>(
            AgentKeys.Disposed,
            ev =>
            {
                EffectHandle? h = null;
                lock (gate)
                {
                    if (handles.TryGetValue(ev.Agent.Session.Id, out h))
                        handles.Remove(ev.Agent.Session.Id);
                }
                if (h is not null)
                    h.DisposeAsync().AsTask().GetAwaiter().GetResult();
            },
            new EventOptions(Global: true));

        _ = prompt;
        return ValueTask.CompletedTask;
    }
}

public static class SessionControlGuards
{
    public static void ValidateTarget(
        string callerSessionId,
        string targetSessionId,
        WorkspaceRegistry workspaces,
        bool isSubagentOwned)
    {
        if (string.Equals(callerSessionId, targetSessionId, StringComparison.Ordinal))
            throw new SessionMessageException("A session cannot message itself.", SessionMessageErrorCodes.Self);
        if (workspaces.IsSessionArchived(targetSessionId))
            throw new SessionMessageException($"Session '{targetSessionId}' is archived.", SessionMessageErrorCodes.Archived);
        if (isSubagentOwned)
            throw new SessionMessageException($"Session '{targetSessionId}' is owned by a subagent.", SessionMessageErrorCodes.SubagentOwned);
    }
}

public sealed class SessionListToolsPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-tool-session-list";
    public IReadOnlyList<string> Inject => ["tools", "sessionQuery"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var tools = ctx.Get(ToolsKeys.Tools);
        var query = ctx.Get(WorkspaceKeys.Query);

        tools.Register(ToolBuilder.DefineTool<ListWorkspacesArgs, ListWorkspacesOutput>(
            name: "list_workspace",
            description: "List local workspaces in registry order.",
            isConcurrencySafe: _ => true,
            execute: (args, _) =>
            {
                var items = query.ListWorkspaces(args.Limit ?? SessionQueryService.DefaultPageLimit, args.Offset ?? 0);
                return ValueTask.FromResult(new ListWorkspacesOutput(items));
            },
            render: (_, output) => [new TextBlock(Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(output)))]));

        tools.Register(ToolBuilder.DefineTool<ListSessionsArgs, ListSessionsOutput>(
            name: "list_session",
            description: "List non-subagent sessions with pagination and optional workspace/archived filters.",
            isConcurrencySafe: _ => true,
            execute: async (args, _) =>
            {
                var items = await query.ListSessionsAsync(new SessionListQuery(
                    WorkspaceId: args.WorkspaceId,
                    Archived: args.Archived ?? false,
                    Limit: args.Limit ?? SessionQueryService.DefaultPageLimit,
                    Offset: args.Offset ?? 0)).ConfigureAwait(false);
                return new ListSessionsOutput(items);
            },
            render: (_, output) => [new TextBlock(Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(output)))]));

        return ValueTask.CompletedTask;
    }
}

public sealed class SessionControlToolsPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-tool-session-control";
    public IReadOnlyList<string> Inject => ["tools", "agents", "workspaceRegistry"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var tools = ctx.Get(ToolsKeys.Tools);
        var agents = ctx.Get(AgentKeys.Agents);
        var ws = ctx.Get(WorkspaceKeys.Workspaces);

        tools.Register(ToolBuilder.DefineTool<SendSessionMessageArgs, SendSessionMessageOutput>(
            name: "send_session_message",
            description: "Send a message to another live ordinary session in this local runtime.",
            isConcurrencySafe: _ => false,
            execute: (args, runCtx) =>
            {
                if (runCtx.Agent is not IAgent caller)
                    throw new HarnessException("send_session_message requires a live calling agent.", ToolErrorCodes.ExecutionFailed);

                var target = agents.Get(args.TargetSessionId)
                    ?? throw new HarnessException($"Target session '{args.TargetSessionId}' is not live.", ToolErrorCodes.ExecutionFailed);

                var isSubagentOwned = string.Equals(target.Session.Header.Origin, "subagent", StringComparison.Ordinal);
                SessionControlGuards.ValidateTarget(caller.Session.Id, target.Session.Id, ws, isSubagentOwned);

                var msg = new UserMessage(
                    Id: $"session-msg-{Guid.NewGuid():N}",
                    Content: [new TextBlock(args.Text)],
                    Source: new UserMessageSource("session-message", caller.Session.Id));
                target.Followup(msg);
                return ValueTask.FromResult(new SendSessionMessageOutput(true, target.Session.Id));
            },
            render: (_, output) => [new TextBlock(Encoding.UTF8.GetString(LosslessJson.SerializeToUtf8Bytes(output)))]));

        return ValueTask.CompletedTask;
    }
}
