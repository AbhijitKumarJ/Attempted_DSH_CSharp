using Cordis.Net.Loader;
using Dsh.Compaction.Basic;
using Dsh.Context;
using Dsh.Interaction.ActionCards;
using Dsh.Llm.AuxiliaryModel;
using Dsh.Session.Search.Sqlite;
using Dsh.Session.Persistence.Sqlite;
using Dsh.Workspace;
using Dsh.Presets;
using Dsh.Core.Commands;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Fs;
using Dsh.Interaction.Approval;
using Dsh.Interaction.UserQuestions;
using Dsh.Llm.Core;
using Dsh.Llm.Generic;
using Dsh.Plan.Mode;
using Dsh.Llm.DeepSeek;
using Dsh.Core.ToolExecutor.Ptc;
using Dsh.Ptc.Runtime.Node;
using Dsh.Sandbox.Local;
using Dsh.Sandbox.Policy;
using Dsh.Subagent.Core;
using Dsh.Subagent.InProcess;
using Dsh.Tool.Subagent;
using Dsh.Subagent.External;
using Dsh.Acp.Server;
using Dsh.Acp.Server.Mcp;
using Dsh.Workflow;
using Dsh.Goal;
using Dsh.Headless;
using Dsh.Sdk.App;
using Dsh.Sdk.Server;
using Dsh.Session.Persistence.Jsonl;
using Dsh.Session.Projection;
using Dsh.Session.WorkingDirectory;
using Dsh.Tool.Fs;
using Dsh.Tool.FsSearch;
using Dsh.Tool.ReadImage;
using Dsh.Tool.ShellPersistent;

namespace Dsh.Cli;

public static class DefaultPluginCatalog
{
    public static PluginCatalog Create(
        Func<Task>? waitForTreeSettlementAsync = null,
        Action<int>? onExit = null)
    {
        var catalog = new PluginCatalog();

        catalog.Register<AgentRegistryPlugin>("@dsh/agent");
        catalog.Register<LlmRuntimePlugin>("@dsh/llm");
        catalog.Register<DeepSeekApiKeyPlugin>("@dsh/llm-deepseek-api-key");
        catalog.Register<OpenAiCompatiblePlugin>("@dsh/llm-openai-compatible");
        catalog.Register<AnthropicCompatiblePlugin>("@dsh/llm-anthropic-compatible");
        catalog.Register<SessionStorePlugin>("@dsh/session");
        catalog.Register<JsonlSessionPersistencePlugin>("@dsh/session-persistence-jsonl");
        catalog.Register<SessionCheckpointPolicyPlugin>("@dsh/session-checkpoint-policy");
        catalog.Register<SystemPromptPlugin>("@dsh/system-prompt");
        catalog.Register<ToolsPlugin>("@dsh/tools");
        catalog.Register("@dsh/tool-executor-native", static () => new NativeToolExecutorPlugin());
        catalog.Register<WorkingDirectoryServicePlugin>("@dsh/working-directory");
        catalog.Register<WorkingDirectoryToolPlugin>("@dsh/tool-working-directory");
        catalog.Register<PersistentShellServicePlugin>("@dsh/tool-shell-persistent");
        catalog.Register<BashToolPlugin>("@dsh/tool-bash");
        catalog.Register<PwshToolPlugin>("@dsh/tool-pwsh");
        catalog.Register<ReadImageToolPlugin>("@dsh/tool-read-image");

        // dsh-base: sandbox policy, approval, confined filesystem and file/search tools.
        catalog.Register<SandboxPolicyPlugin>("@dsh/sandbox-policy");
        catalog.Register<UserApprovalPlugin>("@dsh/user-approval");
        catalog.Register<LocalSandboxPlugin>("@dsh/sandbox-local");
        catalog.Register<SandboxedFileSystemPlugin>("@dsh/fs-sandbox");
        catalog.Register<LocalFileSystemPlugin>("@dsh/fs-local");
        catalog.Register<FsObservationPolicyPlugin>("@dsh/fs-observation-policy");
        catalog.Register<FsToolsPlugin>("@dsh/tool-fs");
        catalog.Register<FsSearchToolsPlugin>("@dsh/tool-fs-search");

        // Programmatic Tool Calling (opt in via the PTC patch overlay).
        catalog.Register<NodePtcRuntimePlugin>("@dsh/ptc-runtime-node");
        catalog.Register<PtcToolExecutorPlugin>("@dsh/tool-executor-ptc");

        // Interactive collaboration: slash commands, user questions and plan mode.
        catalog.Register<CommandsPlugin>("@dsh/commands");
        catalog.Register<UserQuestionsPlugin>("@dsh/user-questions");
        catalog.Register<AskUserQuestionToolPlugin>("@dsh/tool-ask-user");
        catalog.Register<PlanModePlugin>("@dsh/plan-mode");

        // Subagent delegation: runtime, local providers and model-facing tools.
        catalog.Register<SubagentPlugin>("@dsh/subagent");
        catalog.Register<SpawnInProcessSubagentPlugin>("@dsh/subagent-spawn-in-process");
        catalog.Register<ForkInProcessSubagentPlugin>("@dsh/subagent-fork-in-process");
        catalog.Register<SubagentDelegationToolPlugin>("@dsh/tool-subagent");
        catalog.Register<SubagentDelegationToolPlugin>("@dsh/tool-subagent-fork");
        catalog.Register<SubagentControlToolPlugin>("@dsh/tool-subagent-control");
        catalog.Register<AcpSubagentPlugin>("@dsh/subagent-acp");
        catalog.Register<SubprocessSubagentPlugin>("@dsh/subagent-subprocess");

        // Automation-only ACP stdio server (zero-option acp profile).
        catalog.Register<AcpAppStartupPlugin>("@dsh/acp-app-startup");
        catalog.Register<AcpServerPlugin>("@dsh/acp-server");
        catalog.Register<AcpMcpBinderPlugin>("@deepseek-ai/dsh-acp-mcp-binder");

        // Scripted multi-agent orchestration (dsh-base).
        catalog.Register<SubagentWorkflowEnginePlugin>("@deepseek-ai/dsh-workflow-ptc");
        catalog.Register<WorkflowToolPlugin>("@deepseek-ai/dsh-tool-workflow");

        // Same-session multi-round goals.
        catalog.Register<GoalPlugin>("@deepseek-ai/dsh-goal");
        catalog.Register<GoalRoundDriverPlugin>("@deepseek-ai/dsh-goal-round-driver");
        catalog.Register<GoalToolPlugin>("@deepseek-ai/dsh-tool-goal");
        catalog.Register<GoalCommandPlugin>("@deepseek-ai/dsh-command-goal");

        // One-shot headless runner.
        catalog.Register<HeadlessStartupPlugin>("headless-startup");
        catalog.Register<HeadlessRunnerPlugin>("headless-runner");

        catalog.Register<AgentLoopPlugin>("@dsh/agent-loop");
        catalog.Register("sdk-jsonrpc-server", () => new SdkJsonRpcServerPlugin(waitForTreeSettlementAsync, onExit));
        catalog.Register<SdkAppStartupPlugin>("@dsh/sdk-app");

        // Additional shipped core plugins available to user profile overlays.
        catalog.Register<SessionProjectionPlugin>("@dsh/session-projection");
        catalog.Register<TokenMeterPlugin>("@dsh/token-meter");
        catalog.Register<ToolResultPrunerPlugin>("@dsh/compaction-tool-result-pruner");
        catalog.Register<BasicCompactionPlugin>("@dsh/compaction-basic");

        // v0.4.0 opt-in context and reminder plugins (default bundles unchanged).
        catalog.Register<WorkingDirectoryContextPlugin>("@deepseek-ai/dsh-working-directory-context");
        catalog.Register<ProgressUpdatesPlugin>("@deepseek-ai/dsh-progress-updates");
        catalog.Register<LatestReminderPlugin>("@deepseek-ai/dsh-latest-reminder");
        catalog.Register<AuxiliaryModelPlugin>("@deepseek-ai/dsh-auxiliary-model");
        catalog.Register<AuxiliaryModelSlotPlugin>("@deepseek-ai/dsh-auxiliary-model/slot");
        catalog.Register<ActionCardsPlugin>("@deepseek-ai/dsh-action-cards");
        catalog.Register<SqliteSessionSearchPlugin>("@deepseek-ai/dsh-session-search-sqlite");
        catalog.Register<SqliteSessionPersistencePlugin>("@deepseek-ai/dsh-session-persistence-sqlite");
        catalog.Register<WorkspaceRegistryPlugin>("@deepseek-ai/dsh-workspace");
        catalog.Register<SessionTitlePlugin>("@deepseek-ai/dsh-session-title");
        catalog.Register<SessionQueryPlugin>("@deepseek-ai/dsh-session-query");
        catalog.Register<SessionEnvironmentPlugin>("@deepseek-ai/dsh-session-environment");
        catalog.Register<SessionListToolsPlugin>("@deepseek-ai/dsh-tool-session-list");
        catalog.Register<SessionControlToolsPlugin>("@deepseek-ai/dsh-tool-session-control");
        catalog.Register<AgentInstructionsPlugin>("@deepseek-ai/dsh-agent-instructions");
        catalog.Register<CompactCommandPlugin>("@deepseek-ai/dsh-command-compact");
        catalog.Register<PersonaPlugin>("@deepseek-ai/dsh-persona");
        catalog.Register<SkillFilesystemPlugin>("@deepseek-ai/dsh-skill-filesystem");
        catalog.Register<SdkPresetPlugin>("@deepseek-ai/dsh-sdk-preset");

        return catalog;
    }
}
