using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.AgentLoop;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Session.WorkingDirectory;
using Dsh.Tool.ShellPersistent;
using Xunit;

namespace Dsh.SdkMinimal.Tests;

public sealed class PersistentShellTests : IDisposable
{
    private readonly string _tempDir;

    public PersistentShellTests()
    {
        _tempDir = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.Combine(Path.GetTempPath(), $"dsh-m5-t3-{Guid.NewGuid():N}")));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        if (OperatingSystem.IsLinux())
        {
            var statPath = $"/proc/{pid}/stat";
            try
            {
                if (!File.Exists(statPath))
                    return false;

                var stat = File.ReadAllText(statPath);
                var closeParen = stat.LastIndexOf(')');
                if (closeParen >= 0 && closeParen + 2 < stat.Length)
                {
                    var state = stat[closeParen + 2];
                    return state is not ('Z' or 'X');
                }
            }
            catch
            {
                return false;
            }
        }

        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static async Task<int> WaitForPidFileAsync(string pidFile, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(pidFile))
            {
                var raw = (await File.ReadAllTextAsync(pidFile)).Trim();
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) && pid > 0)
                    return pid;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException($"Timed out waiting for pid file '{pidFile}'.");
    }

    private static async Task WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsProcessAlive(pid))
                return;
            await Task.Delay(25);
        }

        Assert.False(IsProcessAlive(pid), $"Process {pid} is still alive after {timeout.TotalMilliseconds}ms.");
    }

    [Fact]
    public void ShellPersistentConfig_ParsesTypedAndYamlMaps_WithInvariantCultureAndValidation()
    {
        var defaults = ShellPersistentConfigParser.Parse(null);
        Assert.Equal(300_000, defaults.TimeoutMs);
        Assert.Equal(256 * 1024, defaults.MaxOutputBytes);
        Assert.Null(defaults.ShellExecutable);

        var typed = new ShellPersistentConfig(TimeoutMs: 12_500, MaxOutputBytes: 4096, ShellExecutable: "/bin/bash");
        Assert.Equal(typed, ShellPersistentConfigParser.Parse(typed));

        var prevCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            var parsedYaml = ShellPersistentConfigParser.Parse(new Dictionary<string, object?>
            {
                ["timeoutMs"] = "15000",
                ["maxOutputBytes"] = 8192L,
                ["shellExecutable"] = "  /usr/bin/bash  "
            });

            Assert.Equal(15_000, parsedYaml.TimeoutMs);
            Assert.Equal(8192, parsedYaml.MaxOutputBytes);
            Assert.Equal("/usr/bin/bash", parsedYaml.ShellExecutable);
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
        }

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ShellPersistentConfigParser.Parse(new ShellPersistentConfig(TimeoutMs: 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ShellPersistentConfigParser.Parse(new Dictionary<string, object?> { ["maxOutputBytes"] = -1 }));
        Assert.Throws<ArgumentException>(() =>
            ShellPersistentConfigParser.Parse("invalid-config"));
    }

    [Fact]
    public async Task PersistentShellProcess_PreservesEnvVarsFunctionsHeredocsAndCwd_AcrossCommands()
    {
        var subDir = Path.Combine(_tempDir, "sub dir");
        Directory.CreateDirectory(subDir);

        await using var shell = new PersistentShellProcess(ShellKind.Bash, _tempDir);

        var r1 = await shell.ExecuteAsync("export DSH_TEST_VAR='hello_world'\ngreet() { echo \"hi $1\"; }", _tempDir, null, CancellationToken.None);
        Assert.Equal(0, r1.ExitCode);
        Assert.Equal(_tempDir, r1.WorkingDirectory);

        var r2 = await shell.ExecuteAsync("echo \"$DSH_TEST_VAR\"\ngreet alice", _tempDir, null, CancellationToken.None);
        Assert.Equal(0, r2.ExitCode);
        Assert.Contains("hello_world", r2.Stdout, StringComparison.Ordinal);
        Assert.Contains("hi alice", r2.Stdout, StringComparison.Ordinal);

        var r3 = await shell.ExecuteAsync("cat <<'EOF'\nline1\nline2\nEOF", _tempDir, null, CancellationToken.None);
        Assert.Equal(0, r3.ExitCode);
        Assert.Equal("line1\nline2\n", r3.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal));

        var r4 = await shell.ExecuteAsync("cd 'sub dir'", _tempDir, null, CancellationToken.None);
        Assert.Equal(0, r4.ExitCode);
        Assert.Equal(subDir, r4.WorkingDirectory);

        // Next call passes new desiredWorkingDirectory == subDir, env and cwd remain intact
        var r5 = await shell.ExecuteAsync("pwd && echo \"$DSH_TEST_VAR\"", subDir, null, CancellationToken.None);
        Assert.Equal(0, r5.ExitCode);
        Assert.Contains(subDir, r5.Stdout, StringComparison.Ordinal);
        Assert.Contains("hello_world", r5.Stdout, StringComparison.Ordinal);

        // Non-zero exit code + separate stderr + no trailing newline
        var r6 = await shell.ExecuteAsync("printf 'raw-out'; printf 'raw-err' >&2; (exit 17)", subDir, null, CancellationToken.None);
        Assert.Equal(17, r6.ExitCode);
        Assert.Equal("raw-out", r6.Stdout);
        Assert.Equal("raw-err", r6.Stderr);
        Assert.False(r6.TimedOut);

        // Still alive after non-zero exit
        var r7 = await shell.ExecuteAsync("echo still_alive", subDir, null, CancellationToken.None);
        Assert.Equal(0, r7.ExitCode);
        Assert.Contains("still_alive", r7.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PersistentShellProcess_BoundsLargeStdoutAndStderr_WithoutDroppingSentinel_AndNextCommandWorksCleanly()
    {
        const int maxBytes = 512;
        await using var shell = new PersistentShellProcess(
            ShellKind.Bash,
            _tempDir,
            new ShellPersistentConfig(MaxOutputBytes: maxBytes));

        // Emit >50KB on stdout (single long line without newlines) and >50KB on stderr, then exit 5
        var cmd = "head -c 65536 /dev/zero | tr '\\0' 'A'\nhead -c 65536 /dev/zero | tr '\\0' 'B' >&2\n(exit 5)";
        var r1 = await shell.ExecuteAsync(cmd, _tempDir, null, CancellationToken.None);

        Assert.Equal(5, r1.ExitCode);
        Assert.True(r1.Truncated);
        Assert.InRange(Encoding.UTF8.GetByteCount(r1.Stdout), 1, maxBytes);
        Assert.InRange(Encoding.UTF8.GetByteCount(r1.Stderr), 1, maxBytes);
        Assert.DoesNotContain("__DSH_DONE_", r1.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("__DSH_ERR_", r1.Stderr, StringComparison.Ordinal);

        // Next command must not read stale truncated bytes
        var r2 = await shell.ExecuteAsync("echo after_truncation", _tempDir, null, CancellationToken.None);
        Assert.Equal(0, r2.ExitCode);
        Assert.False(r2.Truncated);
        Assert.Equal("after_truncation\n", r2.Stdout);
        Assert.Equal(string.Empty, r2.Stderr);
    }

    [Fact]
    public async Task PersistentShellProcess_HandlesPrematureExitAndSyntaxError_AndRespawnsCleanly()
    {
        await using var shell = new PersistentShellProcess(ShellKind.Bash, _tempDir);

        var r1 = await shell.ExecuteAsync("echo bye; exit 42", _tempDir, null, CancellationToken.None);
        Assert.Equal(42, r1.ExitCode);
        Assert.Contains("bye", r1.Stdout, StringComparison.Ordinal);

        var r2 = await shell.ExecuteAsync("echo respawned", _tempDir, null, CancellationToken.None);
        Assert.Equal(0, r2.ExitCode);
        Assert.Equal("respawned\n", r2.Stdout);

        var r3 = await shell.ExecuteAsync("if then", _tempDir, null, CancellationToken.None);
        Assert.NotEqual(0, r3.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(r3.Stderr));

        var r4 = await shell.ExecuteAsync("echo recovered_from_syntax", _tempDir, null, CancellationToken.None);
        Assert.Equal(0, r4.ExitCode);
        Assert.Equal("recovered_from_syntax\n", r4.Stdout);
    }

    [Fact]
    public async Task PersistentShellProcess_TimeoutAndCancellation_KillEntireProcessTree_AndRespawnCleanly()
    {
        await using var shell = new PersistentShellProcess(ShellKind.Bash, _tempDir);

        var pidFileTimeout = Path.Combine(_tempDir, "timeout.pid");
        var timeoutCmd = $"sleep 30 &\necho $! > '{pidFileTimeout}'\nwait";
        var timeoutRes = await shell.ExecuteAsync(timeoutCmd, _tempDir, timeoutMs: 250, CancellationToken.None);

        Assert.True(timeoutRes.TimedOut);
        Assert.Equal(-1, timeoutRes.ExitCode);

        var timedOutChildPid = await WaitForPidFileAsync(pidFileTimeout, TimeSpan.FromSeconds(2));
        await WaitForProcessExitAsync(timedOutChildPid, TimeSpan.FromSeconds(3));

        // Shell respawns cleanly after timeout
        var afterTimeout = await shell.ExecuteAsync("echo recovered", _tempDir, null, CancellationToken.None);
        Assert.Equal(0, afterTimeout.ExitCode);
        Assert.Equal("recovered\n", afterTimeout.Stdout);

        // External CancellationToken cancellation kills tree and rethrows OperationCanceledException
        var pidFileCancel = Path.Combine(_tempDir, "cancel.pid");
        using var cts = new CancellationTokenSource();
        var cancelTask = shell.ExecuteAsync(
            $"sleep 30 &\necho $! > '{pidFileCancel}'\nwait",
            _tempDir,
            timeoutMs: 30_000,
            cts.Token);

        var cancelChildPid = await WaitForPidFileAsync(pidFileCancel, TimeSpan.FromSeconds(3));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelTask);
        await WaitForProcessExitAsync(cancelChildPid, TimeSpan.FromSeconds(3));

        var afterCancel = await shell.ExecuteAsync("echo after_cancel", _tempDir, null, CancellationToken.None);
        Assert.Equal(0, afterCancel.ExitCode);
        Assert.Equal("after_cancel\n", afterCancel.Stdout);
    }

    [Fact]
    public async Task PersistentShellProcess_BackgroundJobWithInheritedStdio_CompletesImmediately_AndIsKilledOnDispose()
    {
        var pidFile = Path.Combine(_tempDir, "bg.pid");
        var shell = new PersistentShellProcess(ShellKind.Bash, _tempDir);

        var sw = Stopwatch.StartNew();
        var res = await shell.ExecuteAsync(
            $"sleep 20 &\necho $! > '{pidFile}'\necho bg_started",
            _tempDir,
            timeoutMs: 5000,
            CancellationToken.None);
        sw.Stop();

        Assert.Equal(0, res.ExitCode);
        Assert.Equal("bg_started\n", res.Stdout);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3), $"Background job blocked completion ({sw.Elapsed}).");

        var bgPid = await WaitForPidFileAsync(pidFile, TimeSpan.FromSeconds(2));
        await shell.DisposeAsync();
        await WaitForProcessExitAsync(bgPid, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task PersistentShellService_SyncsWorkingDirectoryBidirectionally_AndKillsTreesOnSessionAndPluginDisposal()
    {
        var dirA = Path.Combine(_tempDir, "dirA");
        var dirB = Path.Combine(dirA, "dirB");
        var dirC = Path.Combine(_tempDir, "dirC");
        Directory.CreateDirectory(dirB);
        Directory.CreateDirectory(dirC);

        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig(IncludeRuntimeContext: false)).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        await root.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(dirA)).AwaitAsync();
        await root.Plugin(new WorkingDirectoryToolPlugin()).AwaitAsync();
        await root.Plugin(new PersistentShellServicePlugin()).AwaitAsync();
        await root.Plugin(new BashToolPlugin()).AwaitAsync();

        var agents = root.Get(AgentKeys.Agents);
        var sessions = root.Get(SessionKeys.Sessions);
        var tools = root.Get(ToolsKeys.Tools);
        var wd = root.Get(WorkingDirectoryKeys.WorkingDirectory);
        var sp = root.Get(SystemPromptKeys.SystemPrompt);
        Assert.True(root.TryGet(ShellKeys.Shell, out var shellSvc));

        var wdChanges = new List<string>();
        root.On<(Dsh.Core.Session.Session Session, string Path)>(
            WorkingDirectoryKeys.Changed,
            pair => wdChanges.Add(pair.Path),
            new EventOptions(Global: true));

        var handle = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "sess-shell-sync",
            Cwd: dirA));
        var agent = handle.Agent;

        // 1. Shell cd updates WorkingDirectoryService + WorkingDirectoryKeys.Changed + runtime context
        var cdResult = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c1", "bash", new JsonObject { ["command"] = "cd dirB && echo $$" }.ToJsonString())],
            ScopeKey: agent,
            Agent: agent))).Results[0];

        Assert.False(cdResult.IsError);
        var shellPid = int.Parse(cdResult.CanonicalOutput!.Value.GetProperty("stdout").GetString()!.Trim(), CultureInfo.InvariantCulture);
        Assert.True(IsProcessAlive(shellPid));
        Assert.Equal(dirB, wd.Get(agent.Session));
        Assert.Contains(dirB, wdChanges);

        var promptAfterCd = await sp.AssembleAsync(new AssembleRequest(ScopeKey: agent, Agent: agent));
        Assert.Equal($"Current working directory: {dirB}", Assert.Single(promptAfterCd.ContextSections).Content);

        // 2. External change_working_directory updates shell's working directory on next command
        var toolCd = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c2", "change_working_directory", new JsonObject { ["path"] = dirC }.ToJsonString())],
            ScopeKey: agent,
            Agent: agent))).Results[0];
        Assert.False(toolCd.IsError);

        var pwdRes = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c3", "bash", new JsonObject { ["command"] = "pwd -P" }.ToJsonString())],
            ScopeKey: agent,
            Agent: agent))).Results[0];
        Assert.False(pwdRes.IsError);
        Assert.Equal(dirC, pwdRes.CanonicalOutput!.Value.GetProperty("stdout").GetString()!.Trim());

        // 3. Disposing session/agent triggers SessionKeys.Disposed and kills shell process tree cleanly
        await handle.DisposeAsync();
        await WaitForProcessExitAsync(shellPid, TimeSpan.FromSeconds(3));

        // 4. Second session killed when root.Fiber.DisposeAsync() runs
        var handle2 = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "sess-shell-dispose",
            Cwd: dirA));
        var pid2Res = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c4", "bash", """{"command":"echo $$"}""")],
            ScopeKey: handle2.Agent,
            Agent: handle2.Agent))).Results[0];
        Assert.False(pid2Res.IsError);
        var shellPid2 = int.Parse(pid2Res.CanonicalOutput!.Value.GetProperty("stdout").GetString()!.Trim(), CultureInfo.InvariantCulture);
        Assert.True(IsProcessAlive(shellPid2));

        await root.Fiber.DisposeAsync();
        await WaitForProcessExitAsync(shellPid2, TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task BashToolPlugin_And_PwshToolPlugin_RegisterSchemas_AndHandleErrorsCleanly()
    {
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        await root.Plugin(new PersistentShellServicePlugin()).AwaitAsync();
        await root.Plugin(new BashToolPlugin(), new Dictionary<string, object?>
        {
            ["timeoutMs"] = "5000",
            ["maxOutputBytes"] = "4096"
        }).AwaitAsync();
        await root.Plugin(new PwshToolPlugin(), new ShellPersistentConfig(
            TimeoutMs: 5000,
            MaxOutputBytes: 4096,
            ShellExecutable: "nonexistent-pwsh-binary-for-test")).AwaitAsync();

        var tools = root.Get(ToolsKeys.Tools);
        var agents = root.Get(AgentKeys.Agents);

        var resolved = await tools.ResolveAsync();
        var bashTool = resolved.Get("bash");
        var pwshTool = resolved.Get("pwsh");
        Assert.NotNull(bashTool);
        Assert.NotNull(pwshTool);
        Assert.Null(bashTool!.TimeoutMs);
        Assert.Null(pwshTool!.TimeoutMs);
        Assert.False(bashTool.IsConcurrencySafe(JsonDocument.Parse("""{"command":"echo hi"}""").RootElement));
        Assert.False(pwshTool.IsConcurrencySafe(JsonDocument.Parse("""{"command":"echo hi"}""").RootElement));

        var schemaText = bashTool.ParameterSchema.GetRawText();
        Assert.Contains("command", schemaText, StringComparison.Ordinal);
        Assert.Contains("timeoutMs", schemaText, StringComparison.Ordinal);

        await using var handle = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "sess-tool-test",
            Cwd: _tempDir));
        var agent = handle.Agent;

        // Missing agent -> ExecutionFailed
        var noAgent = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c-noagent", "bash", """{"command":"echo hi"}""")]))).Results[0];
        Assert.True(noAgent.IsError);
        Assert.Equal(ToolErrorCodes.ExecutionFailed, noAgent.Error?.Code);

        // Empty command -> InvalidArguments
        var emptyCmd = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c-empty", "bash", """{"command":"   "}""")],
            ScopeKey: agent,
            Agent: agent))).Results[0];
        Assert.True(emptyCmd.IsError);
        Assert.Equal(ToolErrorCodes.InvalidArguments, emptyCmd.Error?.Code);

        // Successful bash execution renders [exit code: 0]
        var okRes = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c-ok", "bash", """{"command":"echo hello_tool"}""")],
            ScopeKey: agent,
            Agent: agent))).Results[0];
        Assert.False(okRes.IsError);
        var textBlock = Assert.IsType<TextBlock>(Assert.Single(okRes.Content));
        Assert.Contains("hello_tool", textBlock.Text, StringComparison.Ordinal);
        Assert.Contains("[exit code: 0]", textBlock.Text, StringComparison.Ordinal);

        // Missing pwsh executable -> ExecutionFailed cleanly without crashing
        var pwshMissing = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c-pwsh", "pwsh", """{"command":"Write-Output hi"}""")],
            ScopeKey: agent,
            Agent: agent))).Results[0];
        Assert.True(pwshMissing.IsError);
        Assert.Equal(ToolErrorCodes.ExecutionFailed, pwshMissing.Error?.Code);

        // Non-positive timeoutMs or > configured TimeoutMs -> InvalidArguments
        var badTimeout = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c-bad-to", "bash", """{"command":"echo hi","timeoutMs":0}""")],
            ScopeKey: agent,
            Agent: agent))).Results[0];
        Assert.True(badTimeout.IsError);
        Assert.Equal(ToolErrorCodes.InvalidArguments, badTimeout.Error?.Code);

        var overMaxTimeout = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c-over-to", "bash", """{"command":"echo hi","timeoutMs":5001}""")],
            ScopeKey: agent,
            Agent: agent))).Results[0];
        Assert.True(overMaxTimeout.IsError);
        Assert.Equal(ToolErrorCodes.InvalidArguments, overMaxTimeout.Error?.Code);

        // Pipeline CancellationToken abort -> ToolErrorCodes.Aborted and shell resets cleanly
        using var abortCts = new CancellationTokenSource();
        var abortedTask = tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c-abort", "bash", """{"command":"sleep 20"}""")],
            ScopeKey: agent,
            Agent: agent,
            CancellationToken: abortCts.Token)).AsTask();
        await Task.Delay(150);
        abortCts.Cancel();
        var abortedRes = (await abortedTask).Results[0];
        Assert.True(abortedRes.IsError);
        Assert.Equal(ToolErrorCodes.Aborted, abortedRes.Error?.Code);

        var postAbort = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c-post-abort", "bash", """{"command":"echo post_abort"}""")],
            ScopeKey: agent,
            Agent: agent))).Results[0];
        Assert.False(postAbort.IsError);
        Assert.Contains("post_abort", postAbort.CanonicalOutput!.Value.GetProperty("stdout").GetString(), StringComparison.Ordinal);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task PersistentShellProcess_SerializesConcurrentCalls_AndTruncatesUtf8Safely()
    {
        await using var shell = new PersistentShellProcess(
            ShellKind.Bash,
            _tempDir,
            new ShellPersistentConfig(MaxOutputBytes: 15));

        var t1 = shell.ExecuteAsync("sleep 0.1; echo first", _tempDir, null, CancellationToken.None);
        var t2 = shell.ExecuteAsync("echo second", _tempDir, null, CancellationToken.None);

        var results = await Task.WhenAll(t1, t2);
        Assert.Equal("first\n", results[0].Stdout);
        Assert.Equal("second\n", results[1].Stdout);
        Assert.False(results[0].Truncated);
        Assert.False(results[1].Truncated);

        // 4-byte UTF-8 emojis (🚀 = 4 bytes each -> 10 emojis = 40 bytes > 15 bytes)
        var utf8Res = await shell.ExecuteAsync("printf '🚀🚀🚀🚀🚀🚀🚀🚀🚀🚀'", _tempDir, null, CancellationToken.None);
        Assert.True(utf8Res.Truncated);
        Assert.InRange(Encoding.UTF8.GetByteCount(utf8Res.Stdout), 1, 15);
        Assert.Equal("🚀🚀🚀", utf8Res.Stdout);
    }

    [Fact]
    public async Task PersistentShellService_WorksStandaloneWithoutWorkingDirectoryService()
    {
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        await root.Plugin(new PersistentShellServicePlugin()).AwaitAsync();
        await root.Plugin(new BashToolPlugin()).AwaitAsync();

        var agents = root.Get(AgentKeys.Agents);
        var tools = root.Get(ToolsKeys.Tools);

        var subDir = Path.Combine(_tempDir, "standalone-sub");
        Directory.CreateDirectory(subDir);

        await using var handle = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "sess-standalone-shell",
            Cwd: _tempDir));

        var res1 = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c1", "bash", """{"command":"cd standalone-sub && pwd -P"}""")],
            ScopeKey: handle.Agent,
            Agent: handle.Agent))).Results[0];

        Assert.False(res1.IsError);
        Assert.Equal(subDir, res1.CanonicalOutput!.Value.GetProperty("workingDirectory").GetString());
        Assert.Equal(subDir, res1.CanonicalOutput.Value.GetProperty("stdout").GetString()!.Trim());

        var res2 = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c2", "bash", """{"command":"pwd -P"}""")],
            ScopeKey: handle.Agent,
            Agent: handle.Agent))).Results[0];

        Assert.False(res2.IsError);
        Assert.Equal(subDir, res2.CanonicalOutput!.Value.GetProperty("workingDirectory").GetString());
        Assert.Equal(subDir, res2.CanonicalOutput.Value.GetProperty("stdout").GetString()!.Trim());

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task PersistentShellProcess_ConcurrentDisposeDuringInFlightAndQueuedExecute_CancelsCleanlyWithoutLeaksOrSemaphoreThrow()
    {
        var pidFile = Path.Combine(_tempDir, "inflight-dispose.pid");
        var shell = new PersistentShellProcess(ShellKind.Bash, _tempDir);

        var inFlightTask = shell.ExecuteAsync(
            $"sleep 30 &\necho $! > '{pidFile}'\nwait",
            _tempDir,
            timeoutMs: 30_000,
            CancellationToken.None);

        var childPid = await WaitForPidFileAsync(pidFile, TimeSpan.FromSeconds(3));

        // Queue a second command waiting on _commandGate while the first is mid-flight
        var queuedTask = shell.ExecuteAsync(
            "echo should_not_run",
            _tempDir,
            timeoutMs: 30_000,
            CancellationToken.None);

        await Task.Delay(50);

        // Concurrent DisposeAsync must abort both cleanly without ObjectDisposedException on SemaphoreSlim
        await shell.DisposeAsync();

        var inFlightEx = await Record.ExceptionAsync(() => inFlightTask);
        Assert.IsAssignableFrom<OperationCanceledException>(inFlightEx);

        var queuedEx = await Record.ExceptionAsync(() => queuedTask);
        Assert.True(
            queuedEx is OperationCanceledException or ObjectDisposedException,
            $"Unexpected queued exception: {queuedEx}");
        if (queuedEx is ObjectDisposedException ode)
            Assert.Equal(nameof(PersistentShellProcess), ode.ObjectName);

        await WaitForProcessExitAsync(childPid, TimeSpan.FromSeconds(3));

        // Subsequent ExecuteAsync after disposal throws ObjectDisposedException for PersistentShellProcess
        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => shell.ExecuteAsync("echo after_dispose", _tempDir, null, CancellationToken.None));
    }

    [Fact]
    public async Task BashToolPlugin_DefaultTimeout_PreservesPartialOutputAndRendersTimedOut()
    {
        var root = new HarnessContext();
        await root.Plugin(new LlmRuntimePlugin()).AwaitAsync();
        await root.Plugin(new SessionStorePlugin()).AwaitAsync();
        await root.Plugin(new SystemPromptPlugin()).AwaitAsync();
        await root.Plugin(new ToolsPlugin()).AwaitAsync();
        await root.Plugin(new NativeToolExecutorPlugin()).AwaitAsync();
        await root.Plugin(new AgentRegistryPlugin()).AwaitAsync();
        await root.Plugin(new AgentLoopPlugin()).AwaitAsync();
        await root.Plugin(new PersistentShellServicePlugin()).AwaitAsync();
        await root.Plugin(new BashToolPlugin(), new ShellPersistentConfig(TimeoutMs: 250)).AwaitAsync();

        var agents = root.Get(AgentKeys.Agents);
        var tools = root.Get(ToolsKeys.Tools);

        await using var handle = await agents.CreateAsync(new CreateAgentOptions(
            SessionId: "sess-default-timeout",
            Cwd: _tempDir));

        // Omit per-call timeoutMs so configured default (250ms) governs execution.
        var res = (await tools.ExecuteAsync(new ToolBatchInput(
            Calls: [new ToolCallBlock("c-to", "bash", """{"command":"echo partial_before_timeout; sleep 5"}""")],
            ScopeKey: handle.Agent,
            Agent: handle.Agent))).Results[0];

        Assert.False(res.IsError);
        Assert.NotNull(res.CanonicalOutput);
        Assert.True(res.CanonicalOutput!.Value.GetProperty("timedOut").GetBoolean());
        Assert.Equal(-1, res.CanonicalOutput.Value.GetProperty("exitCode").GetInt32());
        Assert.Contains("partial_before_timeout", res.CanonicalOutput.Value.GetProperty("stdout").GetString(), StringComparison.Ordinal);

        var rendered = Assert.IsType<TextBlock>(Assert.Single(res.Content)).Text;
        Assert.Contains("partial_before_timeout", rendered, StringComparison.Ordinal);
        Assert.Contains("[timed out]", rendered, StringComparison.Ordinal);
        Assert.Contains("[exit code: -1]", rendered, StringComparison.Ordinal);

        await root.Fiber.DisposeAsync();
    }

    [Fact]
    public async Task PersistentShellProcess_CdFailure_FailsFastWithoutExecutingCommandInOldCwd()
    {
        var doomedDir = Path.Combine(_tempDir, "doomed-dir");
        var markerFile = Path.Combine(_tempDir, "should-not-exist.txt");
        Directory.CreateDirectory(doomedDir);

        await using var shell = new PersistentShellProcess(ShellKind.Bash, _tempDir);

        // Warm up persistent shell in _tempDir.
        var warmup = await shell.ExecuteAsync("echo ready", _tempDir, null, CancellationToken.None);
        Assert.Equal(0, warmup.ExitCode);

        // Delete target dir before next command that requests desiredWorkingDirectory == doomedDir.
        Directory.Delete(doomedDir);

        var res = await shell.ExecuteAsync($"echo ran > '{markerFile}'", doomedDir, null, CancellationToken.None);
        Assert.NotEqual(0, res.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(res.Stderr));
        Assert.False(File.Exists(markerFile), "Command should not execute when cd to desiredWorkingDirectory fails.");
    }
}
