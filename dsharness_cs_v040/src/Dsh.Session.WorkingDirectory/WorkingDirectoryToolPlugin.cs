using System.ComponentModel;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;

namespace Dsh.Session.WorkingDirectory;

public sealed record GetWorkingDirectoryArgs;

public sealed record GetWorkingDirectoryOutput(string WorkingDirectory);

public sealed record ChangeWorkingDirectoryArgs(
    [property: Description("Target directory path (absolute or relative to the current working directory).")]
    string Path);

public sealed record ChangeWorkingDirectoryOutput(
    string PreviousDirectory,
    string CurrentDirectory);

public sealed class WorkingDirectoryToolPlugin : IPlugin
{
    private const string SectionId = "working-directory";

    private sealed class TrackedAgent(IAgent agent)
    {
        public IAgent Agent { get; } = agent;
        public EffectHandle? Handle { get; set; }
    }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, TrackedAgent> _tracked = new(StringComparer.Ordinal);

    public string Name => "@dsh/tool-working-directory";
    public IReadOnlyList<string> Inject => ["workingDirectory", "agents", "tools", "sessions", "systemPrompt"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var wd = ctx.Get(WorkingDirectoryKeys.WorkingDirectory);
        var agents = ctx.Get(AgentKeys.Agents);
        var tools = ctx.Get(ToolsKeys.Tools);

        foreach (var existing in agents.List())
            UpdateAgentContextSection(existing, wd.Get(existing.Session));

        ctx.On<IAgent, object?>(AgentKeys.Created, agent =>
        {
            UpdateAgentContextSection(agent, wd.Get(agent.Session));
            return ValueTask.FromResult<object?>(null);
        }, new EventOptions(Global: true));

        ctx.On<AgentDisposedPayload>(AgentKeys.Disposed, payload =>
        {
            RemoveAgentContextSection(payload.Agent.Id);
        }, new EventOptions(Global: true));

        ctx.On<(Dsh.Core.Session.Session Session, string Path)>(WorkingDirectoryKeys.Changed, pair =>
        {
            List<IAgent> targets;
            lock (_gate)
            {
                targets = _tracked.Values
                    .Where(t => string.Equals(t.Agent.Session.Id, pair.Session.Id, StringComparison.Ordinal))
                    .Select(t => t.Agent)
                    .ToList();
            }

            foreach (var agent in targets)
                UpdateAgentContextSection(agent, pair.Path);
        }, new EventOptions(Global: true));

        ctx.Effect(async () => await DisposeAllTrackedAsync().ConfigureAwait(false), "dispose-working-directory-sections");

        tools.Register(ToolBuilder.DefineTool<GetWorkingDirectoryArgs, GetWorkingDirectoryOutput>(
            name: "get_working_directory",
            description: "Return the active working directory for the current session.",
            isConcurrencySafe: _ => true,
            execute: (_, runContext) =>
            {
                if (runContext.Agent is not IAgent agent)
                    throw new HarnessException("get_working_directory requires an active agent.", ToolErrorCodes.ExecutionFailed);

                return ValueTask.FromResult(new GetWorkingDirectoryOutput(wd.Get(agent.Session)));
            },
            render: (_, output) => [new TextBlock(output.WorkingDirectory)]));

        tools.Register(ToolBuilder.DefineTool<ChangeWorkingDirectoryArgs, ChangeWorkingDirectoryOutput>(
            name: "change_working_directory",
            description: "Change the active working directory for the current session. Relative paths resolve against the current working directory.",
            isConcurrencySafe: _ => false,
            execute: async (args, runContext) =>
            {
                if (runContext.Agent is not IAgent agent)
                    throw new HarnessException("change_working_directory requires an active agent.", ToolErrorCodes.ExecutionFailed);

                if (string.IsNullOrWhiteSpace(args.Path))
                    throw new HarnessException("'path' is required.", ToolErrorCodes.InvalidArguments);

                var previous = wd.Get(agent.Session);
                try
                {
                    var current = await wd.SetAsync(agent.Session, args.Path, "tool").ConfigureAwait(false);
                    return new ChangeWorkingDirectoryOutput(previous, current);
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
                {
                    throw new HarnessException(ex.Message, ToolErrorCodes.ExecutionFailed, ex);
                }
                catch (ArgumentException ex)
                {
                    throw new HarnessException(ex.Message, ToolErrorCodes.InvalidArguments, ex);
                }
            },
            render: (_, output) =>
                [new TextBlock($"Changed working directory from '{output.PreviousDirectory}' to '{output.CurrentDirectory}'.")]));

        return ValueTask.CompletedTask;
    }

    private void UpdateAgentContextSection(IAgent agent, string path)
    {
        EffectHandle? previousHandle;
        lock (_gate)
        {
            if (agent.Context.Fiber.State != FiberState.Active ||
                !agent.Context.TryGet(SystemPromptKeys.SystemPrompt, out var sp))
            {
                return;
            }

            if (!_tracked.TryGetValue(agent.Id, out var entry))
            {
                entry = new TrackedAgent(agent);
                _tracked[agent.Id] = entry;
            }

            previousHandle = entry.Handle;
            entry.Handle = sp.RegisterContextSection(new ContextSection(
                Id: SectionId,
                Content: $"Current working directory: {path}",
                Priority: 10,
                Required: true));
        }

        if (previousHandle is not null)
            previousHandle.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private void RemoveAgentContextSection(string agentId)
    {
        EffectHandle? handle = null;
        lock (_gate)
        {
            if (_tracked.Remove(agentId, out var entry))
                handle = entry.Handle;
        }

        if (handle is not null)
            handle.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async ValueTask DisposeAllTrackedAsync()
    {
        List<EffectHandle> handles = [];
        lock (_gate)
        {
            foreach (var entry in _tracked.Values)
            {
                if (entry.Handle is not null)
                    handles.Add(entry.Handle);
            }
            _tracked.Clear();
        }

        foreach (var handle in handles)
            await handle.DisposeAsync().ConfigureAwait(false);
    }
}
