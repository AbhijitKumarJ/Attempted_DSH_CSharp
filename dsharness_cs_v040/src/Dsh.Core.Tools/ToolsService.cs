using Cordis.Net;
using Dsh.Core.Scope;
using Dsh.Core.SystemPrompt;
using Dsh.Llm.Core;

namespace Dsh.Core.Tools;

public static class ToolsKeys
{
    public static readonly ServiceKey<ToolsService> Tools = new("tools");

    public static readonly EventKey<ToolExecutionRequest, PreToolDecision> PreExecute = new("tools/pre-execute");
    public static readonly EventKey<ToolExecutionRequest, ToolExecutionResult> Execute = new("tools/execute");
    public static readonly EventKey<PostToolContext, ToolExecutionResult> PostExecute = new("tools/post-execute");
    public static readonly EventKey<ToolExecutionResult> Result = new("tools/result");
}

public sealed class ToolsPlugin : IPlugin
{
    public string Name => "@dsh/tools";
    public IReadOnlyList<string> Inject => ["systemPrompt"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var service = new ToolsService(ctx);
        ctx.Provide(ToolsKeys.Tools, service);

        // Contribute step-resolved tool schemas & executor instructions to SystemPrompt.
        var systemPrompt = ctx.Get(SystemPromptKeys.SystemPrompt);
        systemPrompt.RegisterToolProvider(async req =>
        {
            var resolved = await service.ResolveAsync(new ToolResolveContext(
                ScopeKey: req.ScopeKey,
                Agent: req.Agent,
                Provider: req.Provider,
                Model: req.Model,
                CancellationToken: req.CancellationToken)).ConfigureAwait(false);

            var executor = service.ResolveExecutor(req.ScopeKey);
            if (executor is null)
                return new ToolProviderResult(resolved.ToSchemas(), []);

            return new ToolProviderResult(
                executor.GetWireSchemas(resolved),
                executor.GetPromptSections(resolved));
        });

        return ValueTask.CompletedTask;
    }
}

public sealed class ToolsService : HarnessService
{
    private sealed record RegisteredTool(IToolDefinition Definition, ToolWhenPredicate? When);

    private sealed class ToolLayer : IScopeLayer
    {
        public NamedEntries<RegisteredTool> Tools { get; } = new();
        public AnonymousEntries<IReadOnlySet<string>> Restrictions { get; } = new();
        public AnonymousEntries<ToolGuardDelegate> Guards { get; } = new();
        public NamedEntries<IToolExecutor> Executor { get; } = new();

        public bool IsEmpty =>
            Tools.IsEmpty && Restrictions.IsEmpty && Guards.IsEmpty && Executor.IsEmpty;
    }

    private readonly ScopedLayers<ToolLayer> _layers = new(() => new ToolLayer());
    private readonly ToolPipeline _pipeline;

    public ToolsService(HarnessContext defContext) : base(defContext)
    {
        _pipeline = new ToolPipeline(defContext.Root, CollectGuards);
    }

    public EffectHandle Register(IToolDefinition tool, ToolRegistrationOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(tool);
        var scopeKey = ScopeRuntime.ScopeOf(UseContext);
        var layer = _layers.GetOrCreateFor(UseContext);
        return layer.Tools.Set(UseContext, tool.Name, new RegisteredTool(tool, options?.When), () => _layers.PruneIfEmpty(scopeKey));
    }

    /// <summary>Restricts visible tools in the caller's scope to the intersection of allowed names.</summary>
    public EffectHandle Restrict(IEnumerable<string> allowedNames)
    {
        ArgumentNullException.ThrowIfNull(allowedNames);
        var scopeKey = ScopeRuntime.ScopeOf(UseContext);
        var layer = _layers.GetOrCreateFor(UseContext);
        var set = new HashSet<string>(allowedNames, StringComparer.Ordinal);
        return layer.Restrictions.Add(UseContext, set, () => _layers.PruneIfEmpty(scopeKey));
    }

    /// <summary>Installs a monotonic guard that can deny calls in this scope and its descendants.</summary>
    public EffectHandle Guard(ToolGuardDelegate guard)
    {
        ArgumentNullException.ThrowIfNull(guard);
        var scopeKey = ScopeRuntime.ScopeOf(UseContext);
        var layer = _layers.GetOrCreateFor(UseContext);
        return layer.Guards.Add(UseContext, guard, () => _layers.PruneIfEmpty(scopeKey));
    }

    /// <summary>Registers the tool executor for this scope (at most one per scope).</summary>
    public EffectHandle RegisterExecutor(IToolExecutor executor)
    {
        ArgumentNullException.ThrowIfNull(executor);
        var scopeKey = ScopeRuntime.ScopeOf(UseContext);
        var layer = _layers.GetOrCreateFor(UseContext);
        if (!layer.Executor.IsEmpty)
            throw new InvalidOperationException("Scope already has a registered tool executor; only one executor is permitted per scope.");

        return layer.Executor.Set(UseContext, "executor", executor, () => _layers.PruneIfEmpty(scopeKey));
    }

    public IToolExecutor? ResolveExecutor(object? scopeKey = null)
    {
        IToolExecutor? nearest = null;
        foreach (var layer in _layers.LayersFor(scopeKey))
        {
            foreach (var (_, exec) in layer.Executor.Snapshot())
                nearest = exec;
        }
        return nearest;
    }

    public async ValueTask<ResolvedToolSet> ResolveAsync(ToolResolveContext? context = null)
    {
        context ??= new ToolResolveContext();

        var merged = new Dictionary<string, RegisteredTool>(StringComparer.Ordinal);
        var order = new List<string>();
        HashSet<string>? allowedIntersection = null;

        foreach (var layer in _layers.LayersFor(context.ScopeKey))
        {
            foreach (var (name, reg) in layer.Tools.Snapshot())
            {
                if (!merged.ContainsKey(name)) order.Add(name);
                merged[name] = reg;
            }

            foreach (var restriction in layer.Restrictions.Snapshot())
            {
                if (allowedIntersection is null)
                    allowedIntersection = new HashSet<string>(restriction, StringComparer.Ordinal);
                else
                    allowedIntersection.IntersectWith(restriction);
            }
        }

        var admitted = new List<IToolDefinition>();
        foreach (var name in order)
        {
            if (allowedIntersection is not null && !allowedIntersection.Contains(name))
                continue;

            var reg = merged[name];
            if (reg.When is not null && !await reg.When(context).ConfigureAwait(false))
                continue;

            admitted.Add(reg.Definition);
        }

        return new ResolvedToolSet(admitted);
    }

    public async ValueTask<ToolBatchResult> ExecuteAsync(ToolBatchInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var executor = ResolveExecutor(input.ScopeKey)
            ?? throw new HarnessException("No tool executor is registered for this scope.", ToolErrorCodes.NoExecutor);

        var resolved = input.ResolvedTools ?? await ResolveAsync(new ToolResolveContext(
            ScopeKey: input.ScopeKey,
            Agent: input.Agent,
            CancellationToken: input.CancellationToken)).ConfigureAwait(false);

        return await executor.ExecuteBatchAsync(input, resolved, _pipeline).ConfigureAwait(false);
    }

    private IReadOnlyList<ToolGuardDelegate> CollectGuards(object? scopeKey)
    {
        var guards = new List<ToolGuardDelegate>();
        foreach (var layer in _layers.LayersFor(scopeKey))
            guards.AddRange(layer.Guards.Snapshot());
        return guards;
    }
}
