using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Llm.Core;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.PlanAndQuestions.Tests;

public sealed class TestAgent(HarnessContext ctx, SessionModel session) : IAgent
{
    private sealed class EmptyInbox : IAgentInbox
    {
        public IReadOnlyList<UserMessage> NextTurn => [];
        public IReadOnlyList<UserMessage> NextStep => [];
    }

    public List<UserMessage> Followups { get; } = [];
    public List<UserMessage> Steers { get; } = [];
    public List<UserMessage> Injected { get; } = [];

    public string Id => session.Id;
    public SessionModel Session => session;
    public HarnessContext Context => ctx;
    public AgentOptions Options { get; } = new();
    public AgentStatus Status { get; set; } = AgentStatus.Idle;
    public IAgentInbox Inbox { get; } = new EmptyInbox();

    public ModelSelection? CurrentModel() => null;
    public void SelectModel(ModelSelection selection) { }
    public void Send(UserMessage message, InboxTarget target, bool wakeup)
    {
        if (target == InboxTarget.NextTurn) Followups.Add(message);
        else Steers.Add(message);
    }
    public void Followup(UserMessage message) => Followups.Add(message);
    public void Steer(UserMessage message) => Steers.Add(message);
    public void Inject(UserMessage message) => Injected.Add(message);
    public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
    public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
    public Task WhenIdleAsync() => Task.CompletedTask;
}
