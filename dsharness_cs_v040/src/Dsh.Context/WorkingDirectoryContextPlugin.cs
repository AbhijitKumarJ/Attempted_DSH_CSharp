using System.Text.Encodings.Web;
using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.SystemPrompt;
using Dsh.Session.WorkingDirectory;

namespace Dsh.Context;

public sealed record WorkingDirectoryContextConfig(bool Required = true);

/// <summary>
/// Opt-in scoped working-directory runtime context ported from <c>@deepseek-ai/dsh-working-directory-context</c>.
/// Coexists with <c>@dsh/tool-working-directory</c>.
/// </summary>
public sealed class WorkingDirectoryContextPlugin : IPlugin
{
    public const string ContextId = "working-directory:current";

    public string Name => "@deepseek-ai/dsh-working-directory-context";
    public IReadOnlyList<string> Inject => ["systemPrompt", "workingDirectory"];

    public static string FormatContext(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        // Zero-reflection JSON string escaping compatible with NativeAOT without HTML-escaping path chars (&, ', +).
        var encoded = JsonEncodedText.Encode(directory, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
        return $"Current working directory: \"{encoded}\".";
    }

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        var required = ParseRequired(config);
        var prompt = ctx.Get(SystemPromptKeys.SystemPrompt);
        var wd = ctx.Get(WorkingDirectoryKeys.WorkingDirectory);
        var gate = new Lock();
        var sessionHandles = new Dictionary<string, EffectHandle>(StringComparer.Ordinal);
        var agentsBySession = new Dictionary<string, IAgent>(StringComparer.Ordinal);

        prompt.RegisterContextSection(new ContextSection(
            Id: ContextId,
            Content: FormatContext(wd.DefaultWorkingDirectory),
            Priority: 0,
            Required: required,
            Interpolate: false));

        ctx.On<IAgent, object?>(
            AgentKeys.Created,
            agent =>
            {
                EffectHandle? previous = null;
                lock (gate)
                {
                    agentsBySession[agent.Session.Id] = agent;
                    if (agent.Context.Fiber.State == FiberState.Active
                        && agent.Context.TryGet(SystemPromptKeys.SystemPrompt, out var scopedPrompt))
                    {
                        if (sessionHandles.TryGetValue(agent.Session.Id, out previous))
                            sessionHandles.Remove(agent.Session.Id);

                        sessionHandles[agent.Session.Id] = scopedPrompt.RegisterContextSection(new ContextSection(
                            Id: ContextId,
                            Content: FormatContext(wd.Get(agent.Session)),
                            Priority: 0,
                            Required: required,
                            Interpolate: false));
                    }
                }
                if (previous is not null)
                    previous.DisposeAsync().AsTask().GetAwaiter().GetResult();
                return ValueTask.FromResult<object?>(null);
            },
            new EventOptions(Global: true));

        ctx.On<AgentDisposedPayload>(
            AgentKeys.Disposed,
            ev =>
            {
                EffectHandle? handle = null;
                lock (gate)
                {
                    agentsBySession.Remove(ev.Agent.Session.Id);
                    if (sessionHandles.TryGetValue(ev.Agent.Session.Id, out handle))
                        sessionHandles.Remove(ev.Agent.Session.Id);
                }
                if (handle is not null)
                    handle.DisposeAsync().AsTask().GetAwaiter().GetResult();
            },
            new EventOptions(Global: true));

        ctx.On<PromptAssembly, PromptAssembly>(
            SystemPromptKeys.Assemble,
            async (assembly, next) =>
            {
                var result = await next().ConfigureAwait(false);
                var updated = result.ContextSections.ToList();
                var index = updated.FindIndex(c => string.Equals(c.Id, ContextId, StringComparison.Ordinal));
                if (index < 0 && required)
                {
                    updated.Insert(0, new ContextSection(
                        ContextId,
                        FormatContext(wd.DefaultWorkingDirectory),
                        Priority: 0,
                        Required: required,
                        Interpolate: false));
                }
                return result with { ContextSections = updated };
            });

        // Scope per-session updates cleanly and dispose the prior EffectHandle to prevent root bleed and leaks.
        ctx.On<(Dsh.Core.Session.Session Session, string Path)>(
            WorkingDirectoryKeys.Changed,
            ev =>
            {
                EffectHandle? previous = null;
                lock (gate)
                {
                    if (!agentsBySession.TryGetValue(ev.Session.Id, out var agent))
                        return;
                    if (agent.Context.Fiber.State != FiberState.Active
                        || !agent.Context.TryGet(SystemPromptKeys.SystemPrompt, out var scopedPrompt))
                    {
                        return;
                    }

                    if (sessionHandles.TryGetValue(ev.Session.Id, out previous))
                        sessionHandles.Remove(ev.Session.Id);

                    sessionHandles[ev.Session.Id] = scopedPrompt.RegisterContextSection(new ContextSection(
                        Id: ContextId,
                        Content: FormatContext(ev.Path),
                        Priority: 0,
                        Required: required,
                        Interpolate: false));
                }
                if (previous is not null)
                    previous.DisposeAsync().AsTask().GetAwaiter().GetResult();
            },
            new EventOptions(Global: true));

        return ValueTask.CompletedTask;
    }

    private static bool ParseRequired(object? config)
    {
        if (config is WorkingDirectoryContextConfig typed)
            return typed.Required;
        if (config is IReadOnlyDictionary<string, object?> map
            && map.TryGetValue("required", out var raw)
            && raw is bool b)
        {
            return b;
        }
        return true;
    }
}
