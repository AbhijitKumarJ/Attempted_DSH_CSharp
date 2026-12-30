using System.Collections;
using System.Text;
using Cordis.Net;
using Cordis.Net.Loader;
using Dsh.Acp.Server;
using Dsh.Core.Agent;
using Dsh.Headless;
using Dsh.Llm.Core;
using Dsh.Sdk.App;

namespace Dsh.Cli;

public sealed record CliHostOptions(
    string Version,
    string? DshHomeOverride = null,
    TextReader? Stdin = null,
    TextWriter? Stdout = null,
    TextWriter? Stderr = null,
    Action<int>? ForceExit = null,
    Action<int>? CompleteExit = null,
    int ShutdownTimeoutMs = ProcessShutdown.DefaultTimeoutMs,
    bool InstallOsSignals = true,
    bool InstallFailLoud = true,
    PluginCatalog? CatalogOverride = null);

/// <summary>Testable host orchestration: composition, signals, single-flight drain and diagnostics.</summary>
public static class ProfileBootRunner
{
    public static async Task<int> RunAsync(IReadOnlyList<string> argv, CliHostOptions options)
    {
        var stdout = options.Stdout ?? new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var stderr = options.Stderr ?? new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true };
        var rawStdin = options.Stdin ?? new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        var stdin = new EofNotifyingTextReader(rawStdin);

        CliInvocation invocation;
        try
        {
            invocation = CliArgs.Parse(argv);
        }
        catch (ArgumentException ex)
        {
            stderr.WriteLine(ex.Message);
            return 1;
        }

        if (invocation.Mode == CliMode.Version)
        {
            stdout.WriteLine(options.Version);
            return 0;
        }

        if (invocation.Mode == CliMode.Help)
        {
            stdout.WriteLine(CliArgs.LauncherHelpText);
            return 0;
        }

        var dshHome = options.DshHomeOverride ?? Environment.GetEnvironmentVariable("DSH_HOME");
        if (string.IsNullOrWhiteSpace(dshHome))
        {
            stderr.WriteLine("dsh: DSH_HOME environment variable is required (dsh never silently reads ~/.dsh).");
            return 2;
        }
        dshHome = Path.GetFullPath(dshHome);

        var explicitProvider = invocation.Provider ?? Environment.GetEnvironmentVariable("DSH_PROVIDER");

        ComposedTree composed;
        try
        {
            var store = new ProfileStore(dshHome, ShippedBundles.Builtins);
            var layers = store.CollectLayers(
                invocation.Profile,
                invocation.DefaultOnly,
                invocation.Patches,
                invocation.FromDefaultProfile,
                explicitProvider);
            composed = ProfileComposer.Compose(layers);
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"dsh: failed to compose profile '{invocation.Profile}': {ex.Message}");
            return 1;
        }

        foreach (var warning in composed.Warnings)
            stderr.WriteLine($"dsh: warning: {warning}");

        if (invocation.Mode == CliMode.DumpConfig)
        {
            stdout.Write(ProfileComposer.RenderDump(composed, invocation.Profile, invocation.DefaultOnly));
            return 0;
        }

        if (invocation.Mode == CliMode.DumpConfigSchema)
        {
            stderr.WriteLine("dsh: --dump-config-schema is not yet enabled in NativeAOT mode.");
            return 1;
        }

        return await BootProfileAsync(invocation, composed, dshHome, stdin, stdout, stderr, options).ConfigureAwait(false);
    }

    private static async Task<int> BootProfileAsync(
        CliInvocation invocation,
        ComposedTree composed,
        string dshHome,
        EofNotifyingTextReader stdin,
        TextWriter stdout,
        TextWriter stderr,
        CliHostOptions options)
    {
        var root = new HarnessContext();
        var appReady = new AppReadyGate();
        using var signalShutdownCts = new CancellationTokenSource();

        Task? disposalTask = null;
        var disposalGate = new Lock();
        var bootSettled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // An app may request exit from inside its startup plugin. Defer teardown until the
        // tree has finished mounting so MountTree never touches an unloading root fiber.
        async Task DisposeOnceCoreAsync()
        {
            await bootSettled.Task.ConfigureAwait(false);
            await root.Fiber.DisposeAsync().ConfigureAwait(false);
        }

        Task DisposeOnceAsync()
        {
            lock (disposalGate)
                return disposalTask ??= DisposeOnceCoreAsync();
        }

        using var shutdown = new ProcessShutdown(
            dispose: DisposeOnceAsync,
            forceExit: options.ForceExit,
            complete: options.CompleteExit,
            writeError: stderr.WriteLine,
            timeoutMs: options.ShutdownTimeoutMs);

        void OnSignalInterrupt(int code)
        {
            try { signalShutdownCts.Cancel(); } catch (ObjectDisposedException) { }
            shutdown.Interrupt(code);
        }

        // Signals own teardown for the entire startup window, not only after boot settles.
        using var signalHost = options.InstallOsSignals
            ? PosixSignalHost.Install(OnSignalInterrupt)
            : null;

        UnhandledExceptionEventHandler? onUnhandled = null;
        EventHandler<UnobservedTaskExceptionEventArgs>? onUnobserved = null;
        if (options.InstallFailLoud)
        {
            onUnhandled = (_, e) =>
            {
                stderr.WriteLine($"dsh: fatal unhandled exception: {e.ExceptionObject}");
                shutdown.Interrupt(1);
            };
            onUnobserved = (_, e) =>
            {
                stderr.WriteLine($"dsh: unobserved task exception: {e.Exception}");
                e.SetObserved();
            };
            AppDomain.CurrentDomain.UnhandledException += onUnhandled;
            TaskScheduler.UnobservedTaskException += onUnobserved;
        }

        try
        {
            var envDict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string k && entry.Value is string v)
                    envDict[k] = v;
            }

            var evalCtx = new ExpressionEvalContext(
                DshHome: dshHome,
                WorkingDirectory: Directory.GetCurrentDirectory(),
                Environment: envDict,
                ResolveService: name => root.Get(new ServiceKey<object>(name)));

            var settledTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var catalog = options.CatalogOverride ?? DefaultPluginCatalog.Create(
                waitForTreeSettlementAsync: () => settledTcs.Task,
                onExit: code => _ = shutdown.ShutdownAsync(code));
            var loader = new CordisLoader(root, catalog, evalCtx);

            var cmdline = new CmdlineService(
                args: invocation.AppArgs,
                requestExitAsync: code => shutdown.ShutdownAsync(code),
                ready: appReady,
                stdinReader: stdin);

            var isHeadless = string.Equals(invocation.Profile, "headless", StringComparison.OrdinalIgnoreCase);

            root.Plugin("dsh-launcher-services", [], ctx =>
            {
                // Headless owns the shared "cmdlineArgs" service name for its own app args.
                if (!isHeadless)
                    ctx.Provide(CmdlineKeys.Args, cmdline);
                ctx.Provide(CmdlineKeys.Ready, appReady);
                if (!isHeadless)
                    ctx.Provide(CmdlineKeys.AppExit, code => shutdown.ShutdownAsync(code));
                // CmdlineKeys.Args and SdkAppKeys.CmdlineArgs share the name "cmdlineArgs";
                // the single registration satisfies both typed keys.
                ctx.Provide(CordisLoader.ServiceKey, loader);

                ctx.Provide(AcpAppKeys.LauncherHooks, new AcpLauncherHooks(
                    Args: invocation.AppArgs,
                    WriteHelpOut: stdout.WriteLine,
                    WriteErr: stderr.WriteLine,
                    RequestExitAsync: code => new ValueTask(shutdown.ShutdownAsync(code)),
                    InputOverride: stdin,
                    OutputOverride: stdout));

                if (isHeadless)
                {
                    ctx.Provide(HeadlessKeys.CmdlineArgs, invocation.AppArgs);
                    ctx.Provide(HeadlessKeys.AppExit, (Action<int>)(code => _ = shutdown.ShutdownAsync(code)));
                    ctx.Provide(HeadlessKeys.Io, new HeadlessIo(
                        Stdout: stdout,
                        Stderr: stderr,
                        ReadStdinAsync: async ct => await stdin.ReadToEndAsync(ct).ConfigureAwait(false),
                        StdinIsTty: () => !Console.IsInputRedirected,
                        Exit: code => _ = shutdown.ShutdownAsync(code)));
                    ctx.Provide(HeadlessKeys.LoaderAwait, () => settledTcs.Task);
                    ctx.Provide(HeadlessKeys.AgentDefaultModel, new HeadlessDefaultModelService(
                        invocation.Provider ?? Environment.GetEnvironmentVariable("DSH_PROVIDER") ?? string.Empty,
                        Environment.GetEnvironmentVariable("DSH_MODEL") ?? string.Empty));
                    ctx.Provide(HeadlessKeys.WorkspacePath, new HeadlessWorkspacePathResolver());
                    ctx.Provide(HeadlessKeys.SubagentBarrier, new HeadlessSubagentTreeBarrier(ctx));
                    ctx.Provide(HeadlessKeys.SandboxPolicy, new HeadlessSandboxPolicyInspector(ctx));
                    ctx.Provide(HeadlessKeys.SessionQuery, new HeadlessSessionQueryService(ctx));
                    ctx.Provide(HeadlessKeys.PermissionPresets, new HeadlessPermissionPresetService());
                    ctx.Provide(HeadlessKeys.ApprovalPolicy, new HeadlessApprovalPolicyService(ctx));
                }
            });

            IDisposable? eofGuard = null;
            if (IsStdioProfile(invocation.Profile))
            {
                appReady.OnReady(() => eofGuard = stdin.OnEof(() => _ = shutdown.ShutdownAsync(0)));
                root.Effect(() =>
                {
                    eofGuard?.Dispose();
                    return ValueTask.CompletedTask;
                }, "dsh.stdio.eof-guard");
            }

            try
            {
                loader.MountTree(composed);
                await loader.AwaitAndAuditAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (signalShutdownCts.IsCancellationRequested)
            {
                // Gates must open before awaiting shutdown: the single disposal promise waits
                // on bootSettled, and a catch body runs before the enclosing finally.
                settledTcs.TrySetResult();
                bootSettled.TrySetResult();
                return await shutdown.WhenCompleted.ConfigureAwait(false);
            }
            catch (StartupException ex)
            {
                settledTcs.TrySetResult();
                bootSettled.TrySetResult();
                WriteStartupDiagnostics(dshHome, invocation.Profile, ex, stderr);
                await shutdown.ShutdownAsync(1).ConfigureAwait(false);
                return await shutdown.WhenCompleted.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                settledTcs.TrySetResult();
                bootSettled.TrySetResult();
                stderr.WriteLine($"dsh: failed mounting profile '{invocation.Profile}': {ex.Message}");
                await shutdown.ShutdownAsync(1).ConfigureAwait(false);
                return await shutdown.WhenCompleted.ConfigureAwait(false);
            }
            finally
            {
                settledTcs.TrySetResult();
                bootSettled.TrySetResult();
            }

            appReady.Commit();
            return await shutdown.WhenCompleted.ConfigureAwait(false);
        }
        finally
        {
            if (onUnhandled is not null)
                AppDomain.CurrentDomain.UnhandledException -= onUnhandled;
            if (onUnobserved is not null)
                TaskScheduler.UnobservedTaskException -= onUnobserved;
        }
    }

    private static bool IsStdioProfile(string profile) =>
        string.Equals(profile, "acp", StringComparison.OrdinalIgnoreCase)
        || string.Equals(profile, "sdk", StringComparison.OrdinalIgnoreCase)
        || string.Equals(profile, "sdk-minimal", StringComparison.OrdinalIgnoreCase);

    private static void WriteStartupDiagnostics(
        string dshHome,
        string profile,
        StartupException ex,
        TextWriter stderr)
    {
        var report = new StringBuilder();
        report.AppendLine($"dsh startup failure for profile '{profile}' at {DateTimeOffset.UtcNow:O}");
        report.AppendLine(ex.Message);
        foreach (var (fiber, err) in ex.Report.Failed)
            report.AppendLine($"  [FAILED]  {fiber}: {err.GetType().Name}: {err.Message}");
        foreach (var (fiber, missing) in ex.Report.Pending)
            report.AppendLine($"  [PENDING] {fiber}: waiting for [{string.Join(", ", missing)}]");

        try
        {
            var logDir = Path.Combine(dshHome, "logs");
            Directory.CreateDirectory(logDir);
            var logPath = Path.Combine(logDir, $"startup-{DateTimeOffset.UtcNow:yyyyMMddTHHmmss}-{Guid.NewGuid():N}.log");
            File.WriteAllText(logPath, report.ToString());
            stderr.WriteLine(report.ToString());
            stderr.WriteLine($"dsh: startup failed. Diagnostics written to {logPath}");
        }
        catch (Exception ioEx)
        {
            stderr.WriteLine($"dsh: failed to write startup log ({ioEx.Message}):");
            stderr.WriteLine(report.ToString());
        }
    }

    private sealed class HeadlessDefaultModelService(string provider, string model) : IAgentDefaultModelService
    {
        public ModelSelection CurrentSelection() => new(provider, model);
    }
}
