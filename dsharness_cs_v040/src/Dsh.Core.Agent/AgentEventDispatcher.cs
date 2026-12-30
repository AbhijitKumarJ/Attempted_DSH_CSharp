using Cordis.Net;
using Dsh.Core.Scope;

namespace Dsh.Core.Agent;

/// <summary>
/// Per-agent dispatcher bound once to the agent's scope carrier. Listener failures are
/// contained at the dispatch boundary so lifecycle progress cannot be vetoed or starved.
/// </summary>
public sealed class AgentEventDispatcher
{
    private readonly HarnessContext _root;
    private readonly IAgent _agent;
    private readonly ScopeTarget<IAgent> _carrier;

    public AgentEventDispatcher(HarnessContext ctx, IAgent agent, ScopeTarget<IAgent>? carrier = null)
    {
        _root = ctx.Root;
        _agent = agent;
        _carrier = carrier ?? ScopeRuntime.Target<IAgent>(agent);
    }

    public ScopeTarget<IAgent> Carrier => _carrier;

    public void EmitStatus(AgentStatus status) =>
        EmitContained(AgentKeys.Status, new AgentStatusPayload(_agent, status));

    public void EmitAssistantStream(AssistantStreamFrame frame) =>
        EmitContained(AgentKeys.AssistantStream, new AssistantStreamPayload(_agent, frame));

    public void EmitError(int turn, int step, Exception error) =>
        EmitContained(AgentKeys.Error, new AgentErrorPayload(_agent, turn, step, error));

    private void EmitContained<TPayload>(EventKey<TPayload> key, TPayload payload)
    {
        try
        {
            _root.Events.Emit(key, payload, _carrier);
        }
        catch
        {
            // Contained at the dispatch boundary.
        }
    }
}
