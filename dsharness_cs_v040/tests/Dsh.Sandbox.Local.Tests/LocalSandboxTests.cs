using System.Diagnostics;
using Dsh.Llm.Core;
using Dsh.Sandbox.Local;
using Dsh.Sandbox.Policy;
using Xunit;

namespace Dsh.Sandbox.Local.Tests;

public sealed class LocalSandboxTests
{
    [Fact]
    public async Task LinuxChain_PrefersBwrap_FallsBackToLandlock_FailsClosedWhenBothUnusable()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"dsh-sb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var policy = new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, tmp, []);

            var bwrapProbes = 0;
            var p1 = new LocalSandboxProvider(internals: new LocalSandboxInternals(
                PlatformOverride: "linux",
                ProbeBwrap: () => { bwrapProbes++; return true; },
                ProbeLandlock: _ => SandboxEnforcement.Full));

            var w1 = await p1.ConfineAsync(["echo", "ok"], new SandboxWrapContext(policy));
            await p1.ConfineAsync(["echo", "ok2"], new SandboxWrapContext(policy));
            Assert.Equal(1, bwrapProbes);
            Assert.Equal("bwrap", w1.Argv[0]);
            Assert.Contains("--unshare-pid", w1.Argv);
            Assert.Contains("--tmpfs", w1.Argv);
            Assert.Equal(SandboxEnforcement.Full, w1.Enforcement);

            var p2 = new LocalSandboxProvider(internals: new LocalSandboxInternals(
                PlatformOverride: "linux",
                ProbeBwrap: () => false,
                ProbeLandlock: _ => SandboxEnforcement.Partial));
            var w2 = await p2.ConfineAsync(["echo", "ok"], new SandboxWrapContext(policy));
            Assert.Equal("landlock-run", w2.Argv[0]);
            Assert.Equal(SandboxEnforcement.Partial, w2.Enforcement);

            var p3 = new LocalSandboxProvider(internals: new LocalSandboxInternals(
                PlatformOverride: "linux",
                ProbeBwrap: () => false,
                ProbeLandlock: _ => null));
            var ex = await Assert.ThrowsAsync<HarnessException>(() =>
                p3.ConfineAsync(["echo", "ok"], new SandboxWrapContext(policy)).AsTask());
            Assert.Equal(SandboxErrorCodes.Unavailable, ex.Code);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task DarwinChain_GeneratesCanonicalSeatbeltProfile()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"dsh-sb-mac-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var provider = new LocalSandboxProvider(internals: new LocalSandboxInternals(PlatformOverride: "darwin"));
            var wrapped = await provider.ConfineAsync(
                ["bash", "-c", "pwd"],
                new SandboxWrapContext(new SandboxExecutionPolicy(SandboxMode.ReadOnly, tmp, [])));

            Assert.Equal("/usr/bin/sandbox-exec", wrapped.Argv[0]);
            Assert.Equal("-p", wrapped.Argv[1]);
            Assert.Contains("(deny file-write*)", wrapped.Argv[2], StringComparison.Ordinal);
            Assert.Contains("(literal \"/dev/null\")", wrapped.Argv[2], StringComparison.Ordinal);
            Assert.Equal(SandboxEnforcement.Full, wrapped.Enforcement);
        }
        finally
        {
            Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsChain_ReportsPartialEnforcement_AndCreatesRevocableSessionTemp()
    {
        var ws = Path.Combine(Path.GetTempPath(), $"dsh-sb-win-{Guid.NewGuid():N}");
        Directory.CreateDirectory(ws);
        try
        {
            await using var provider = new LocalSandboxProvider(
                config: new LocalSandboxConfig(WindowsAclRunnerPrefix: ["dsh.exe", "--windows-acl-run"]),
                internals: new LocalSandboxInternals(PlatformOverride: "win32"));

            var wrapped = await provider.ConfineAsync(
                ["pwsh.exe", "-Command", "Write-Output hi"],
                new SandboxWrapContext(new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, ws, []), SessionId: "s-win"));

            Assert.Equal("dsh.exe", wrapped.Argv[0]);
            Assert.Equal("--windows-acl-run", wrapped.Argv[1]);
            Assert.Contains("--write-sid", wrapped.Argv);
            Assert.Contains("--temp-sid", wrapped.Argv);
            Assert.Equal(SandboxEnforcement.Partial, wrapped.Enforcement);

            var tempIdx = wrapped.Argv.ToList().IndexOf("--temp");
            var privateTemp = wrapped.Argv[tempIdx + 1];
            Assert.True(Directory.Exists(privateTemp));

            await provider.ReleaseSessionAsync("s-win");
            Assert.False(Directory.Exists(privateTemp));
        }
        finally
        {
            Directory.Delete(ws, recursive: true);
        }
    }

    [Fact]
    public void OutcomeClassifier_DistinguishesRunnerFailureFromKernelDenial_AndIgnoresInformationalLandlockLine()
    {
        var landlockConfined = new ConfinedArgv(
            Argv: ["landlock-run", "--", "touch", "/etc/x"],
            Enforcement: SandboxEnforcement.Partial,
            DenialSignatures: ["permission denied"],
            RunnerFailureRules:
            [
                new RunnerFailureRule(
                    FatalSignatures: ["landlock-run: "],
                    AllowedExitCodes: [SandboxProfiles.LandlockFailureExitCode],
                    InformationalLines: ["landlock-run: partial enforcement (older Landlock ABI)"])
            ]);

        var denied = SandboxOutcomeClassifier.Assess(
            landlockConfined,
            exitCode: 1,
            stderrText: "landlock-run: partial enforcement (older Landlock ABI)\ntouch: cannot touch '/etc/x': Permission denied");
        Assert.Equal(SandboxStderrClassification.Denied, denied.Classification);

        var broken = SandboxOutcomeClassifier.Assess(
            landlockConfined,
            exitCode: 125,
            stderrText: "landlock-run: landlock_restrict_self failed: ENOSYS");
        Assert.Equal(SandboxStderrClassification.RunnerFailed, broken.Classification);
    }

    [Fact]
    public async Task DangerFullAccess_BypassesConfinementWithoutProbing()
    {
        var probed = false;
        var provider = new LocalSandboxProvider(internals: new LocalSandboxInternals(
            PlatformOverride: "linux",
            ProbeBwrap: () => { probed = true; return false; },
            ProbeLandlock: _ => null));

        var wrapped = await provider.ConfineAsync(
            ["bash", "-c", "echo free"],
            new SandboxWrapContext(new SandboxExecutionPolicy(SandboxMode.DangerFullAccess, Directory.GetCurrentDirectory(), [])));

        Assert.False(probed);
        Assert.Equal(["bash", "-c", "echo free"], wrapped.Argv);
    }

    [Fact]
    public async Task RealBwrap_WriteOutsideWorkspaceDenied_InsideAllowed()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/bwrap"))
            return;

        var cursor = new DirectoryInfo(AppContext.BaseDirectory);
        while (cursor is not null && !File.Exists(Path.Combine(cursor.FullName, "Dsh.slnx")))
            cursor = cursor.Parent;
        Assert.NotNull(cursor);

        var root = Path.Combine(cursor.FullName, "artifacts", "sandbox-e2e", $"dsh-{Guid.NewGuid():N}");
        var ws = Path.Combine(root, "workspace");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(ws);
        Directory.CreateDirectory(outside);
        try
        {
            var policy = new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, ws, []);
            await using var provider = new LocalSandboxProvider();
            var confined = await provider.ConfineAsync(
                ["/bin/bash", "-c", $"echo inside > '{Path.Combine(ws, "inside.txt")}'; echo outside > '{Path.Combine(outside, "outside.txt")}'"],
                new SandboxWrapContext(policy, "s-bwrap"));

            var psi = new ProcessStartInfo
            {
                FileName = confined.Argv[0],
                WorkingDirectory = ws,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in confined.Argv.Skip(1)) psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi)!;
            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();

            var stderr = await stderrTask;
            Assert.True(File.Exists(Path.Combine(ws, "inside.txt")));
            Assert.False(File.Exists(Path.Combine(outside, "outside.txt")));
            var assessment = SandboxOutcomeClassifier.Assess(confined, proc.ExitCode, stderr);
            Assert.Equal(SandboxStderrClassification.Denied, assessment.Classification);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RootDerivation_RejectsSymlinkedExtraRoot_AndDeduplicatesWorkspace()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dsh-roots-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var extra = Path.Combine(root, "extra");
            Directory.CreateDirectory(extra);
            var policy = new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, root, [root, extra]);
            var roots = SandboxOutcomeClassifier.DeriveWorkspaceWritableRoots(policy);
            Assert.Equal(2, roots.Count);

            var link = Path.Combine(root, "link");
            try
            {
                Directory.CreateSymbolicLink(link, extra);
                var linkedPolicy = new SandboxExecutionPolicy(SandboxMode.WorkspaceWrite, root, [link]);
                var ex = Assert.Throws<HarnessException>(() =>
                    SandboxOutcomeClassifier.DeriveWorkspaceWritableRoots(linkedPolicy));
                Assert.Equal(SandboxErrorCodes.InvalidRoot, ex.Code);
            }
            catch (UnauthorizedAccessException)
            {
                // Symlink creation requires elevated privileges on some hosts.
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
