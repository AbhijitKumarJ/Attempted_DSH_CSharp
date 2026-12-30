namespace Dsh.Cli;

public static class ShippedBundles
{
    public const string SdkMinimalBundleYaml = """
        - insert:
            - id: sdk-app-startup
              name: '@dsh/sdk-app'
              config:
                profile: sdk-minimal
            - id: sdk-jsonrpc-server
              name: sdk-jsonrpc-server
              inject: [sdkAppStartup, agents]
              disabled: !ctx sdkAppStartup.exitedEarly
              config:
                maxTokensAsSuccess: false
            - id: llm
              name: '@dsh/llm'
            - id: session
              name: '@dsh/session'
            - id: sessions
              name: '@dsh/session-persistence-jsonl'
              config:
                directory: !expr dshHomePath('sessions')
                compression: zstd
            - id: session-checkpoint-policy
              name: '@dsh/session-checkpoint-policy'
            - id: system-prompt
              name: '@dsh/system-prompt'
              config:
                includeHarnessIdentity: false
                includeRuntimeContext: false
                personaPrefix: !env DSH_SYSTEM_PROMPT ?? 'You are a helpful software engineer assistant.'
            - id: tools
              name: '@dsh/tools'
            - id: tool-executor-native
              name: '@dsh/tool-executor-native'
            - id: working-directory
              name: '@dsh/working-directory'
              config:
                defaultDirectory: !cwd
            - id: tool-working-directory
              name: '@dsh/tool-working-directory'
            - id: tool-shell-persistent
              name: '@dsh/tool-shell-persistent'
            - id: shell-bash
              name: '@dsh/tool-bash'
              disabled: !platform win32
              config:
                timeoutMs: 300000
            - id: shell-pwsh
              name: '@dsh/tool-pwsh'
              disabled: !platform '!win32'
              config:
                timeoutMs: 300000
            - id: tool-read-image
              name: '@dsh/tool-read-image'
              config:
                attachmentsDirectory: !expr dshHomePath('attachments/v1')
            - id: agent
              name: '@dsh/agent'
            - id: agent-loop
              name: '@dsh/agent-loop'
        """;

    /// <summary>
    /// Full <c>dsh-base</c> coding-agent bundle: confined filesystem, approval escalation,
    /// file/search tools, token metering, compaction and the persistent shell.
    /// </summary>
    public const string BaseBundleYaml = """
        - insert:
            - id: llm
              name: '@dsh/llm'
            - id: session
              name: '@dsh/session'
            - id: session-projection
              name: '@dsh/session-projection'
            - id: sessions
              name: '@dsh/session-persistence-jsonl'
              config:
                directory: !expr dshHomePath('sessions')
                compression: zstd
            - id: session-checkpoint-policy
              name: '@dsh/session-checkpoint-policy'
            - id: system-prompt
              name: '@dsh/system-prompt'
              config:
                includeHarnessIdentity: true
                includeRuntimeContext: true
                personaPrefix: !env DSH_SYSTEM_PROMPT ?? 'You are a coding agent powered by the {{model}} model.'
            - id: tools
              name: '@dsh/tools'
            - id: tool-executor-native
              name: '@dsh/tool-executor-native'
            - id: sandbox-policy
              name: '@dsh/sandbox-policy'
              config:
                mode: !!js process.env.DSH_PERMISSION_MODE ?? 'workspace-write'
                workspaceRoot: !cwd
            - id: sandbox-local
              name: '@dsh/sandbox-local'
            - id: user-approval
              name: '@dsh/user-approval'
              config:
                policy: ask
            - id: filesystem
              name: '@dsh/fs-sandbox'
            - id: fs-observation-policy
              name: '@dsh/fs-observation-policy'
              disabled: true
            - id: working-directory
              name: '@dsh/working-directory'
              config:
                defaultDirectory: !cwd
            - id: tool-working-directory
              name: '@dsh/tool-working-directory'
            - id: tool-fs
              name: '@dsh/tool-fs'
              config:
                read: true
                readImage: true
                write: true
                edit: true
                attachmentsDirectory: !expr dshHomePath('attachments/v1')
            - id: tool-fs-search
              name: '@dsh/tool-fs-search'
            - id: tool-shell-persistent
              name: '@dsh/tool-shell-persistent'
            - id: shell-bash
              name: '@dsh/tool-bash'
              disabled: !platform win32
              config:
                timeoutMs: 300000
            - id: shell-pwsh
              name: '@dsh/tool-pwsh'
              disabled: !platform '!win32'
              config:
                timeoutMs: 300000
            - id: token-meter
              name: '@dsh/token-meter'
            - id: compaction-tool-result-pruner
              name: '@dsh/compaction-tool-result-pruner'
            - id: compaction-basic
              name: '@dsh/compaction-basic'
            - id: commands
              name: '@dsh/commands'
            - id: user-questions
              name: '@dsh/user-questions'
            - id: tool-ask-user
              name: '@dsh/tool-ask-user'
            - id: plan-mode
              name: '@dsh/plan-mode'
            - id: subagent
              name: '@dsh/subagent'
            - id: subagent-spawn-in-process
              name: '@dsh/subagent-spawn-in-process'
              config:
                providerName: spawn
            - id: subagent-fork-in-process
              name: '@dsh/subagent-fork-in-process'
              config:
                providerName: fork
            - id: tool-subagent
              name: '@dsh/tool-subagent'
              config:
                provider: spawn
                toolName: subagent
            - id: tool-subagent-fork
              name: '@dsh/tool-subagent-fork'
              config:
                provider: fork
                toolName: subagent_fork
            - id: tool-subagent-control
              name: '@dsh/tool-subagent-control'
              config:
                interrupt: false
            - id: subagent-acp
              name: '@dsh/subagent-acp'
              disabled: true
            - id: subagent-subprocess
              name: '@dsh/subagent-subprocess'
              disabled: true
            - id: ptc-runtime-node
              name: '@dsh/ptc-runtime-node'
              disabled: true
            - id: tool-executor-ptc
              name: '@dsh/tool-executor-ptc'
              disabled: true
              config:
                maxSubCallsPerMinute: 1024
                maxParallelSubCalls: 10
            - id: goal
              name: '@deepseek-ai/dsh-goal'
            - id: goal-round-driver
              name: '@deepseek-ai/dsh-goal-round-driver'
            - id: tool-goal
              name: '@deepseek-ai/dsh-tool-goal'
            - id: command-goal
              name: '@deepseek-ai/dsh-command-goal'
            - id: workflow-ptc
              name: '@deepseek-ai/dsh-workflow-ptc'
              config:
                provider: spawn
            - id: tool-workflow
              name: '@deepseek-ai/dsh-tool-workflow'
            - id: agent
              name: '@dsh/agent'
            - id: agent-loop
              name: '@dsh/agent-loop'
        """;

    /// <summary>One-shot headless application layered on top of <c>dsh-base</c>.</summary>
    public const string HeadlessBundleYaml = """
        - insert:
            - id: headless-startup
              name: 'headless-startup'
            - id: headless-runner
              name: 'headless-runner'
        """;

    /// <summary>SDK JSON-RPC startup bridge layered on top of <c>dsh-base</c>.</summary>
    public const string SdkAppBundleYaml = """
        - insert:
            - id: sdk-app-startup
              name: '@dsh/sdk-app'
              config:
                profile: sdk
            - id: sdk-jsonrpc-server
              name: sdk-jsonrpc-server
              inject: [sdkAppStartup, agents]
              disabled: !ctx sdkAppStartup.exitedEarly
              config:
                maxTokensAsSuccess: false
        """;

    /// <summary>
    /// Opt-in PTC overlay for <c>--profile sdk</c>: swaps the native tool executor for the
    /// <c>run_code</c> executor backed by the out-of-process Node TypeScript runtime.
    /// </summary>
    public const string PtcPatchYaml = """
        - id: tool-executor-native
          disabled: true
        - id: ptc-runtime-node
          disabled: false
        - id: tool-executor-ptc
          disabled: false
        """;

    /// <summary>Automation-only ACP v1 stdio application layered on dsh-base.</summary>
    public const string AcpAppBundleYaml = """
        - insert:
            - id: acp-app-startup
              name: '@dsh/acp-app-startup'
            - id: acp-mcp-binder
              name: '@deepseek-ai/dsh-acp-mcp-binder'
            - id: acp-server
              name: '@dsh/acp-server'
              config:
                provider: !env DSH_PROVIDER ?? 'unconfigured'
                model: !env DSH_MODEL ?? ''
                advertisedModels: []
        """;

    /// <summary>Explicit opt-in overlay for generic OpenAI-compatible Chat Completions endpoints.</summary>
    public const string OpenAiCompatiblePatchYaml = """
        - insert:
            - id: llm-openai-compatible
              name: '@dsh/llm-openai-compatible'
              config:
                providerName: openai
                apiKeyEnv: OPENAI_API_KEY
                baseUrlEnv: OPENAI_BASE_URL
                contextWindow: !!js Number(process.env.DSH_CONTEXT_WINDOW ?? 128000)
                streamIdleTimeoutMs: 300000
        """;

    /// <summary>Explicit opt-in overlay for generic Anthropic Messages API compatible endpoints.</summary>
    public const string AnthropicCompatiblePatchYaml = """
        - insert:
            - id: llm-anthropic-compatible
              name: '@dsh/llm-anthropic-compatible'
              config:
                providerName: anthropic
                apiKeyEnv: ANTHROPIC_API_KEY
                baseUrlEnv: ANTHROPIC_BASE_URL
                contextWindow: !!js Number(process.env.DSH_CONTEXT_WINDOW ?? 200000)
                streamIdleTimeoutMs: 300000
        """;

    /// <summary>Explicit opt-in overlay for DeepSeek API (only loaded when explicitly requested).</summary>
    public const string DeepSeekPatchYaml = """
        - insert:
            - id: llm-deepseek
              name: '@dsh/llm-deepseek-api-key'
              config:
                providerName: deepseek-official
                apiKeyEnv: DEEPSEEK_API_KEY
                contextWindow: !!js Number(process.env.DSH_CONTEXT_WINDOW ?? 1000000)
                streamIdleTimeoutMs: 172800000
        """;

    public static bool TryGetProviderPatch(string provider, out string normalizedName, out string patchYaml)
    {
        switch (provider.Trim().ToLowerInvariant())
        {
            case "openai":
            case "openai-compatible":
                normalizedName = "openai";
                patchYaml = OpenAiCompatiblePatchYaml;
                return true;
            case "anthropic":
            case "anthropic-compatible":
                normalizedName = "anthropic";
                patchYaml = AnthropicCompatiblePatchYaml;
                return true;
            case "deepseek":
            case "deepseek-official":
                normalizedName = "deepseek";
                patchYaml = DeepSeekPatchYaml;
                return true;
            default:
                normalizedName = string.Empty;
                patchYaml = string.Empty;
                return false;
        }
    }

    public static IReadOnlyDictionary<string, string> Builtins { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["dsh-sdk-minimal"] = SdkMinimalBundleYaml,
            ["dsh-base"] = BaseBundleYaml,
            ["dsh-sdk-app"] = SdkAppBundleYaml,
            ["dsh-acp-app"] = AcpAppBundleYaml,
            ["dsh-headless"] = HeadlessBundleYaml
        };
}
