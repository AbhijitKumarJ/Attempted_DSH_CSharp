using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.Tools;
using Dsh.Llm.Core;

namespace Dsh.Workflow;

public sealed class WorkflowToolPlugin : IPlugin
{
    public string Name => "@deepseek-ai/dsh-tool-workflow";
    public IReadOnlyList<string> Inject => [ToolsKeys.Tools.Name, WorkflowKeys.Engine.Name];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var tools = ctx.Get(ToolsKeys.Tools);

        tools.Register(ToolBuilder.DefineTool<WorkflowToolArgs, WorkflowToolOutput>(
            name: "workflow",
            description: "Run a multi-agent JavaScript orchestration script that spawns managed subagents via await agent({...}), groups progress with phase(title) / log(message), and returns a JSON result.",
            isConcurrencySafe: _ => false,
            execute: async (args, runCtx) =>
            {
                if (runCtx.Agent is not IAgent parent)
                    throw new HarnessException("workflow tool requires a live calling agent.", ToolErrorCodes.ExecutionFailed);

                var engine = ctx.Get(WorkflowKeys.Engine);
                var run = engine.Start(new WorkflowStartRequest(
                    Script: args.Script,
                    Meta: args.Meta,
                    Parent: parent,
                    Args: args.Args,
                    CancellationToken: runCtx.CancellationToken));

                var ledger = new ParentWorkflowLedger(parent.Session, run.Id, runCtx.CallId, run.Meta);

                await using var startSub = ctx.On(WorkflowKeys.AgentStart, ev =>
                {
                    if (ev.Info.Id == run.Id)
                        ledger.AppendMemberStart(ev.Agent);
                }, new EventOptions(Global: true));

                await using var endSub = ctx.On(WorkflowKeys.AgentEnd, ev =>
                {
                    if (ev.Info.Id == run.Id)
                        ledger.AppendMemberEnd(ev.Agent);
                }, new EventOptions(Global: true));

                ledger.AppendRunStart();

                WorkflowResult result;
                try
                {
                    result = await run.Result.ConfigureAwait(false);
                }
                finally
                {
                    await run.DisposeAsync().ConfigureAwait(false);
                }

                ledger.AppendRunEnd(result);

                if (result.StopReason != WorkflowStopReasons.Completed)
                {
                    var code = result.StopReason == WorkflowStopReasons.Cancelled
                        ? WorkflowErrorCodes.Cancelled
                        : WorkflowErrorCodes.ScriptFailed;

                    throw new HarnessException(
                        $"Workflow '{run.Meta.Name}' ended with {result.StopReason}: {result.Error ?? "unknown failure"}",
                        code);
                }

                return new WorkflowToolOutput(
                    RunId: run.Id,
                    StopReason: result.StopReason,
                    AgentsStarted: result.AgentsStarted,
                    Value: result.Value);
            },
            render: (_, output) => [new TextBlock(output.Value.GetRawText())]));

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Appends tool-workflow/* display records to the calling parent session. The first append
    /// failure permanently latches writes off so the log stays a valid prefix.
    /// </summary>
    private sealed class ParentWorkflowLedger(
        Session session,
        string runId,
        string toolCallId,
        WorkflowMeta meta)
    {
        private readonly Lock _gate = new();
        private bool _disabled;
        private bool _runEnded;

        public void AppendRunStart() =>
            TryAppend(WorkflowSessionEventTypes.RunStart, new ToolWorkflowRunStartData(runId, toolCallId, meta));

        public void AppendMemberStart(WorkflowAgentInfo agent) =>
            TryAppend(WorkflowSessionEventTypes.MemberStart, new ToolWorkflowMemberStartData(
                runId, agent.Seq, agent.Label, agent.Phase, agent.ChildId, agent.Provider, agent.Local));

        public void AppendMemberEnd(WorkflowAgentEndInfo agent) =>
            TryAppend(WorkflowSessionEventTypes.MemberEnd, new ToolWorkflowMemberEndData(
                runId, agent.Seq, agent.ChildId, agent.Outcome, agent.Diagnostic));

        public void AppendRunEnd(WorkflowResult result)
        {
            lock (_gate)
            {
                if (_disabled || _runEnded) return;
                _runEnded = true;
                try
                {
                    session.Append(
                        WorkflowSessionEventTypes.RunEnd,
                        new ToolWorkflowRunEndData(runId, result.StopReason, result.AgentsStarted, result.Error));
                }
                catch
                {
                    _disabled = true;
                }
            }
        }

        private void TryAppend(string eventType, object payload)
        {
            lock (_gate)
            {
                if (_disabled || _runEnded) return;
                try
                {
                    session.Append(eventType, payload);
                }
                catch
                {
                    _disabled = true;
                }
            }
        }
    }
}
