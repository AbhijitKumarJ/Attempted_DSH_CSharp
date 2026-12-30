using Dsh.Cli;
using Dsh.Compaction.Basic;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Sdk.App;
using Dsh.Sdk.Protocol;
using Dsh.Session.Persistence.Jsonl;
using Dsh.Session.Projection;
using Dsh.Session.WorkingDirectory;
using Dsh.Tool.ReadImage;
using Dsh.Tool.ShellPersistent;

// Register all compile-time NativeAOT JSON contexts before any plugin parses config or wire frames.
LosslessJson.RegisterResolver(AgentJsonContext.Default);
LosslessJson.RegisterResolver(AgentLoopJsonContext.Default);
LosslessJson.RegisterResolver(JsonlPersistenceJsonContext.Default);
LosslessJson.RegisterResolver(ProjectionJsonContext.Default);
LosslessJson.RegisterResolver(CompactionJsonContext.Default);
LosslessJson.RegisterResolver(SdkProtocolJsonContext.Default);
LosslessJson.RegisterResolver(WorkingDirectoryJsonContext.Default);
LosslessJson.RegisterResolver(PersistentShellJsonContext.Default);
LosslessJson.RegisterResolver(ReadImageJsonContext.Default);
LosslessJson.RegisterResolver(CliJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Sandbox.Policy.SandboxPolicyJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Interaction.Approval.ApprovalJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Tool.Fs.ToolFsJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Tool.FsSearch.FsSearchJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Ptc.Runtime.PtcRuntimeJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Core.ToolExecutor.Ptc.PtcExecutorJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Core.Commands.CommandsJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Interaction.UserQuestions.UserQuestionsJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Plan.Mode.PlanModeJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Subagent.Core.SubagentJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Tool.Subagent.SubagentToolsJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Subagent.External.AcpJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Acp.Server.AcpServerJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Acp.Server.Mcp.McpJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Workflow.WorkflowJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Goal.GoalJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Headless.HeadlessJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Llm.AuxiliaryModel.AuxiliaryModelJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Interaction.ActionCards.ActionCardJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Session.Search.SessionSearchJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Session.Persistence.Sqlite.SqlitePersistenceJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Workspace.WorkspaceJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Presets.PresetsJsonContext.Default);
LosslessJson.RegisterResolver(Dsh.Llm.Generic.GenericLlmJsonContext.Default);

// Windows restricted-token self-exec runner must precede all Cordis boot/logging.
if (args.Length > 0 && args[0] == Dsh.Sandbox.Local.WindowsAclTrampoline.Flag)
    return Dsh.Sandbox.Local.WindowsAclTrampoline.Run(args[1..]);

return await ProfileBootRunner.RunAsync(
    args,
    new CliHostOptions(Version: SdkAppStartupPlugin.DefaultVersion)).ConfigureAwait(false);
