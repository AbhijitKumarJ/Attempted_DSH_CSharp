using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Tools;
using Dsh.Llm.Core;

namespace Dsh.Fs;

/// <summary>
/// Optional read-before-write/edit policy. Disabled by default in <c>dsh-base</c> (opt in with
/// <c>disabled: false</c>); tracks observed versions per <see cref="Dsh.Core.Session.Session"/> owner.
/// </summary>
public sealed class FsObservationPolicyPlugin : IPlugin
{
    public string Name => "@dsh/fs-observation-policy";
    public IReadOnlyList<string> Inject => ["fs"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var state = new ConditionalWeakTable<object, ConcurrentDictionary<string, FsObservation>>();

        static object? ResolveOwner(object? actor) => actor switch
        {
            ToolRunContext { Agent: IAgent a } => a.Session,
            IAgent a => a.Session,
            _ => actor
        };

        ctx.On(FsKeys.Observed, payload =>
        {
            var owner = ResolveOwner(payload.Actor);
            if (owner is null) return;

            var map = state.GetOrCreateValue(owner);
            map[payload.CanonicalPath] = payload.Observation;
        }, new EventOptions(Global: true));

        ctx.On<FsIntentPayload, FsMutationGuard?>(
            FsKeys.WriteIntent,
            (payload, _) =>
            {
                var owner = ResolveOwner(payload.Actor);
                if (owner is null)
                    return ValueTask.FromResult<FsMutationGuard?>(FsMutationGuard.CreateOnly);

                var map = state.GetOrCreateValue(owner);
                if (map.TryGetValue(payload.CanonicalPath, out var obs) && obs is FsObservation.Present p)
                    return ValueTask.FromResult<FsMutationGuard?>(new FsMutationGuard.ReplaceIfVersion(p.Version));

                return ValueTask.FromResult<FsMutationGuard?>(FsMutationGuard.CreateOnly);
            },
            new EventOptions(Global: true));

        ctx.On<FsIntentPayload, FsMutationGuard?>(
            FsKeys.EditIntent,
            (payload, _) =>
            {
                var owner = ResolveOwner(payload.Actor);
                if (owner is null || !state.TryGetValue(owner, out var map) ||
                    !map.TryGetValue(payload.CanonicalPath, out var obs))
                {
                    throw new HarnessException(
                        $"File '{payload.CanonicalPath}' must be read before editing.",
                        FsErrorCodes.NotObserved);
                }

                return obs switch
                {
                    FsObservation.Absent => throw new HarnessException(
                        $"File '{payload.CanonicalPath}' was observed as absent.", FsErrorCodes.NotFound),
                    FsObservation.Present p =>
                        ValueTask.FromResult<FsMutationGuard?>(new FsMutationGuard.ReplaceIfVersion(p.Version)),
                    _ => throw new HarnessException(
                        $"File '{payload.CanonicalPath}' has not been observed.", FsErrorCodes.NotObserved)
                };
            },
            new EventOptions(Global: true));

        return ValueTask.CompletedTask;
    }
}
