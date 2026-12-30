using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Subagent.Core;
using Dsh.Subagent.InProcess;
using Xunit;
using SessionModel = Dsh.Core.Session.Session;

namespace Dsh.Subagent.Tests;

public sealed class SubagentStructuredOutputTests
{
    private const string CaptureToolName = "submit_structured_output";

    private static readonly JsonElement ReviewSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "approved": { "type": "boolean" },
            "severity": { "type": "string", "enum": ["low", "medium", "high"] },
            "findings": { "type": "array", "items": { "type": "string", "minLength": 1 } }
          },
          "required": ["approved", "severity", "findings"],
          "additionalProperties": false
        }
        """).RootElement.Clone();

    [Fact]
    public void JsonSchemaValidator_EnforcesObjectRoot_OneOf_AndAdditionalProperties()
    {
        var stringSchema = JsonDocument.Parse("""{"type":"string"}""").RootElement;
        JsonSchemaValidator.AssertSupportedJsonSchema(stringSchema);
        var ex = Assert.Throws<JsonSchemaException>(() => JsonSchemaValidator.AssertObjectJsonSchema(stringSchema));
        Assert.Contains("object-rooted", ex.Message, StringComparison.Ordinal);

        var badKeyword = JsonDocument.Parse("""{"type":"object","$ref":"#/defs/a"}""").RootElement;
        Assert.Throws<JsonSchemaException>(() => JsonSchemaValidator.AssertObjectJsonSchema(badKeyword));

        var unionSchema = JsonDocument.Parse("""
            {
              "type": "object",
              "properties": { "tag": { "oneOf": [ { "type": "string" }, { "type": "integer" } ] } },
              "required": ["tag"],
              "additionalProperties": false
            }
            """).RootElement;

        JsonSchemaValidator.AssertObjectJsonSchema(unionSchema);
        Assert.Empty(JsonSchemaValidator.ValidateValue(unionSchema, JsonDocument.Parse("""{"tag":42}""").RootElement));
        Assert.NotEmpty(JsonSchemaValidator.ValidateValue(unionSchema, JsonDocument.Parse("""{"tag":true}""").RootElement));
        Assert.NotEmpty(JsonSchemaValidator.ValidateValue(unionSchema, JsonDocument.Parse("""{"tag":"ok","extra":1}""").RootElement));
    }

    [Fact]
    public async Task LocalActivation_ValidatesCapture_AllowsSelfCorrection_AndConcludesTurn()
    {
        var (ctx, factory, root) = await CreateFixtureAsync();
        await using var fiber = ctx.Fiber;
        var subagents = ctx.Get(SubagentKeys.Subagents);

        factory.OnChildFollowup = async (child, childCtx) =>
        {
            Assert.True(childCtx.TryGet(ToolsKeys.Tools, out var tools));
            var resolved = await tools.ResolveAsync(new ToolResolveContext(ScopeOf(child), child));
            Assert.Contains(resolved.Tools, t => t.Name == CaptureToolName);

            var badAttempt = await tools.ExecuteAsync(new ToolBatchInput(
                [new ToolCallBlock("c1", CaptureToolName, """{"approved":true,"extra":123}""")],
                ScopeKey: ScopeOf(child), Agent: child));
            Assert.True(badAttempt.Results[0].IsError);
            Assert.False(badAttempt.TurnConcluded);

            var goodAttempt = await tools.ExecuteAsync(new ToolBatchInput(
                [new ToolCallBlock("c2", CaptureToolName, """{"approved":false,"severity":"high","findings":["SQLi in login"]}""")],
                ScopeKey: ScopeOf(child), Agent: child));
            Assert.False(goodAttempt.Results[0].IsError, goodAttempt.Results[0].Error?.Message);
            Assert.True(goodAttempt.TurnConcluded);

            CommitAssistantTurn(child.Session, "Review complete.");
        };

        var act = await subagents.StartActivationAsync(new SubagentStartRequest(
            root, "spawn", "Audit login handler", Name: "auditor",
            Delivery: SubagentDeliveryMode.Caller,
            ToolFilter: new ToolRestriction(Allow: ["read"]),
            OutputSchema: ReviewSchema));

        var result = await act.Result;
        Assert.True(result.StopReason == SubagentStopReasons.Completed, result.Diagnostic);
        Assert.NotNull(result.Structured);
        Assert.False(result.Structured!.Value.GetProperty("approved").GetBoolean());
        Assert.Equal("high", result.Structured.Value.GetProperty("severity").GetString());
        Assert.Equal("SQLi in login", result.Structured.Value.GetProperty("findings")[0].GetString());
    }

    [Fact]
    public async Task LocalActivation_MissingCapture_SettlesAsErrorWithSafeDiagnostic()
    {
        var (ctx, factory, root) = await CreateFixtureAsync();
        await using var fiber = ctx.Fiber;
        var subagents = ctx.Get(SubagentKeys.Subagents);

        factory.OnChildFollowup = (child, _) =>
        {
            CommitAssistantTurn(child.Session, "Looks fine to me!");
            return Task.CompletedTask;
        };

        var act = await subagents.StartActivationAsync(new SubagentStartRequest(
            root, "fork", "Audit login handler", Delivery: SubagentDeliveryMode.Caller,
            OutputSchema: ReviewSchema));

        var result = await act.Result;
        Assert.Equal(SubagentStopReasons.Error, result.StopReason);
        Assert.Null(result.Structured);
        Assert.Contains("without submitting a valid structured output", result.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LocalActivation_ClosesInputWhileActive_AndDoesNotInheritSchemaOnColdResume()
    {
        var (ctx, factory, root) = await CreateFixtureAsync();
        await using var fiber = ctx.Fiber;
        var subagents = ctx.Get(SubagentKeys.Subagents);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.OnChildFollowup = async (child, childCtx) =>
        {
            await gate.Task;
            await (childCtx.TryGet(ToolsKeys.Tools, out var handlerTools) ? handlerTools : throw new InvalidOperationException("no tools")).ExecuteAsync(new ToolBatchInput(
                [new ToolCallBlock("c1", CaptureToolName, """{"approved":true,"severity":"low","findings":[]}""")],
                ScopeKey: ScopeOf(child), Agent: child));
            CommitAssistantTurn(child.Session, "Done.");
        };

        var act = await subagents.StartActivationAsync(new SubagentStartRequest(
            root, "spawn", "Run audit", Name: "gated",
            Delivery: SubagentDeliveryMode.Parent, OutputSchema: ReviewSchema));

        var closedEx = await Assert.ThrowsAsync<SubagentException>(() =>
            subagents.SendMessageAsync(root, act.ChildId, [new TextBlock("steer")]).AsTask());
        Assert.Equal(SubagentErrorCodes.NotResumable, closedEx.Code);

        gate.SetResult();
        var result = await act.Result;
        Assert.Equal(SubagentStopReasons.Completed, result.StopReason);
        Assert.NotNull(result.Structured);

        factory.OnChildFollowup = async (resumedChild, resumedCtx) =>
        {
            var resolved = await resumedCtx.Get(ToolsKeys.Tools).ResolveAsync(
                new ToolResolveContext(ScopeOf(resumedChild), resumedChild));
            Assert.DoesNotContain(resolved.Tools, t => t.Name == CaptureToolName);
            CommitAssistantTurn(resumedChild.Session, "Resumed without schema.");
        };

        var msgId = await subagents.SendMessageAsync(root, act.ChildId, [new TextBlock("Follow-up after completion")]);
        Assert.False(string.IsNullOrEmpty(msgId));
    }

    [Fact]
    public async Task NonObjectOutputSchema_RejectsBeforeCreatingChildSession()
    {
        var (ctx, _, root) = await CreateFixtureAsync();
        await using var fiber = ctx.Fiber;
        var subagents = ctx.Get(SubagentKeys.Subagents);

        var arraySchema = JsonDocument.Parse("""{"type":"array","items":{"type":"string"}}""").RootElement;
        await Assert.ThrowsAsync<JsonSchemaException>(() => subagents.StartActivationAsync(new SubagentStartRequest(
            root, "spawn", "Return list", OutputSchema: arraySchema)).AsTask());
        Assert.Empty(await subagents.ListDescendantsAsync(root.Session.Id));
    }

    private static object ScopeOf(IAgent agent) =>
        ScopeRuntime.ScopeOf(agent.Context) ?? agent.Id;

    private static async Task<(HarnessContext Ctx, ScriptedFactory Factory, IAgent Root)> CreateFixtureAsync()
    {
        var ctx = new HarnessContext();
        await ctx.Plugin(new SessionStorePlugin()).AwaitAsync();
        await ctx.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await ctx.Plugin(new ToolsPlugin()).AwaitAsync();
        await ctx.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await ctx.Plugin(new AgentRegistryPlugin()).AwaitAsync();

        var factory = new ScriptedFactory(ctx);
        ctx.Get(AgentKeys.Agents).SetFactory(factory);

        await ctx.Plugin(new SubagentPlugin()).AwaitAsync();
        await ctx.Plugin(new SpawnInProcessSubagentPlugin(), new InProcessProviderConfig("spawn")).AwaitAsync();
        await ctx.Plugin(new ForkInProcessSubagentPlugin(), new InProcessProviderConfig("fork")).AwaitAsync();

        var rootHandle = await ctx.Get(AgentKeys.Agents).CreateAsync(new CreateAgentOptions(
            SessionId: "root-so-1", Cwd: Directory.GetCurrentDirectory()));
        return (ctx, factory, rootHandle.Agent);
    }

    private static void CommitAssistantTurn(SessionModel session, string text)
    {
        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        session.Append(
            SessionEventTypes.AssistantMessage,
            new AssistantMessageEventData(
                new AssistantMessage($"a_{Guid.NewGuid():N}", [new TextBlock(text)]), 1, 1),
            new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));
    }

    private sealed class ScriptedFactory(HarnessContext rootCtx) : IAgentFactory
    {
        public Func<IAgent, HarnessContext, Task>? OnChildFollowup { get; set; }

        public Task<AgentHandle> CreateAsync(CreateAgentOptions options, CancellationToken ct = default)
        {
            var sessions = rootCtx.Get(SessionKeys.Sessions);
            var session = sessions.Get(options.SessionId) ?? sessions.Create(
                options.SessionId,
                new CreateSessionOptions(
                    Cwd: options.Cwd,
                    Seed: options.Seed,
                    InheritedEventCount: options.InheritedEventCount ?? 0,
                    IsSeeded: options.IsSeeded || options.Seed is { Count: > 0 },
                    Origin: options.Origin,
                    ParentSession: options.ParentSession,
                    DelegationDepth: options.DelegationDepth,
                    HeaderInheritedEventCount: options.InheritedEventCount,
                    AgentPreset: options.AgentPreset));

            var childScope = ScopeRuntime.CreateScope(rootCtx, options.SessionId);
            var agent = new ScriptedAgent(childScope.Context, session, this);
            options.Setup?.Invoke(childScope.Context, agent);
            rootCtx.Get(AgentKeys.Agents).Enter(agent);

            return Task.FromResult(new AgentHandle(agent, async () =>
            {
                await agent.DisposeAsync();
                rootCtx.Get(AgentKeys.Agents).Leave(agent);
                await childScope.DisposeAsync();
            }));
        }

        public Task<AgentHandle> ResumeAsync(ResumeAgentOptions options, CancellationToken ct = default) =>
            CreateAsync(new CreateAgentOptions(options.ResumeSessionId, options.Cwd), ct);
    }

    private sealed class ScriptedAgent(HarnessContext ctx, SessionModel session, ScriptedFactory factory) : IAgent
    {
        private Task _activeTurn = Task.CompletedTask;
        private sealed class EmptyInbox : IAgentInbox
        {
            public IReadOnlyList<UserMessage> NextTurn => [];
            public IReadOnlyList<UserMessage> NextStep => [];
        }

        public string Id => session.Id;
        public SessionModel Session => session;
        public HarnessContext Context => ctx;
        public AgentOptions Options { get; } = new();
        public AgentStatus Status => _activeTurn.IsCompleted ? AgentStatus.Idle : AgentStatus.Running;
        public IAgentInbox Inbox { get; } = new EmptyInbox();

        public ModelSelection? CurrentModel() => null;
        public void SelectModel(ModelSelection selection) { }
        public void Send(UserMessage message, InboxTarget target, bool wakeup) => Followup(message);
        public void Followup(UserMessage message)
        {
            if (session.Header.Origin == SubagentConstants.Origin && factory.OnChildFollowup is { } handler)
                _activeTurn = Task.Run(() => handler(this, ctx));
        }
        public void Steer(UserMessage message) => Followup(message);
        public void Inject(UserMessage message) { }
        public void Cancel(AgentCancelCause cause, CancelOptions? options = null) { }
        public Task<T> RunMaintenanceAsync<T>(Func<CancellationToken, Task<T>> task) => task(CancellationToken.None);
        public async Task WhenIdleAsync() => await _activeTurn.ConfigureAwait(false);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
