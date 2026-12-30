using Cordis.Net.Loader;
using Dsh.Cli;
using Xunit;

namespace Cordis.Net.Loader.Tests;

public sealed class CliAndProfileStoreTests
{
    [Fact]
    public void CliArgs_ParsesShorthandProfileFlagsAndDoubleDashAppArgs()
    {
        var parsed = CliArgs.Parse(["sdk-minimal", "--patch", "a.yml", "--patch", "b.yml", "--model", "deepseek-chat", "--", "--profile", "ignored-by-launcher"]);

        Assert.Equal(CliMode.Profile, parsed.Mode);
        Assert.Equal("sdk-minimal", parsed.Profile);
        Assert.False(parsed.DefaultOnly);
        Assert.Null(parsed.FromDefaultProfile);
        Assert.Equal(["a.yml", "b.yml"], parsed.Patches);
        Assert.Equal(["--model", "deepseek-chat", "--", "--profile", "ignored-by-launcher"], parsed.AppArgs);
    }

    [Fact]
    public void CliArgs_ParsesDumpDefaultConfigAndFromDefaultProfile()
    {
        var parsed = CliArgs.Parse(["--profile", "my-custom", "--from-default-profile", "web", "--dump-default-config"]);

        Assert.Equal(CliMode.DumpConfig, parsed.Mode);
        Assert.Equal("my-custom", parsed.Profile);
        Assert.True(parsed.DefaultOnly);
        Assert.Equal("web", parsed.FromDefaultProfile);
        Assert.Empty(parsed.AppArgs);
    }

    public static TheoryData<string[]> InvalidInvocations =>
    [
        ["--dump-config"],
        ["desktop"],
        ["--profile", "desktop"],
        ["sdk-minimal", "--dump-config", "--extra"],
        ["--profile"]
    ];

    [Theory]
    [MemberData(nameof(InvalidInvocations))]
    public void CliArgs_RejectsInvalidInvocations(string[] argv)
    {
        Assert.Throws<ArgumentException>(() => CliArgs.Parse(argv));
    }

    [Fact]
    public void CmdlineService_ExposesArgsAndForwardsExitCode()
    {
        int? exitCode = null;
        var svc = new CmdlineService(
            ["--help"],
            code => { exitCode = code; return Task.CompletedTask; },
            new AppReadyGate(),
            new EofNotifyingTextReader(new StringReader(string.Empty)));

        Assert.Equal(["--help"], svc.Args);
        svc.RequestExit(2);
        Assert.Equal(2, exitCode);
    }

    [Fact]
    public void ProfileStore_PrecedenceOrder_BundleThenProfileThenHomeThenCliPatch()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), $"dsh-test-{Guid.NewGuid():N}");
        try
        {
            var bundles = new Dictionary<string, string>
            {
                ["dsh-sdk-minimal"] = """
                    - insert:
                        - id: demo
                          name: '@dsh/demo'
                          config:
                            from: bundle
                    """
            };

            var store = new ProfileStore(tempHome, bundles);
            _ = store.CollectLayers("sdk-minimal", defaultOnly: true, [], null);

            File.WriteAllText(Path.Combine(tempHome, "profiles", "sdk-minimal", "cordis.patch.yml"), """
                - id: demo
                  config:
                    from: profile
                """);

            File.WriteAllText(Path.Combine(tempHome, "cordis.patch.yml"), """
                - id: demo
                  config:
                    from: home
                """);

            var cliPatch = Path.Combine(tempHome, "override.yml");
            File.WriteAllText(cliPatch, """
                - id: demo
                  config:
                    from: cli-patch
                """);

            var layers = store.CollectLayers("sdk-minimal", defaultOnly: false, [cliPatch], null);
            var composed = ProfileComposer.Compose(layers);
            var map = Assert.IsType<ConfigMap>(composed.Rows[0].Config);

            Assert.Equal(new ConfigString("cli-patch"), map.Entries["from"]);
            Assert.Equal(3, composed.Rows[0].PatchedBy.Count);
        }
        finally
        {
            if (Directory.Exists(tempHome)) Directory.Delete(tempHome, recursive: true);
        }
    }

    [Fact]
    public void ProfileStore_FromDefaultProfileAtomicallyReplacesExistingCustomProfile()
    {
        var tempHome = Path.Combine(Path.GetTempPath(), $"dsh-reset-{Guid.NewGuid():N}");
        try
        {
            var bundles = new Dictionary<string, string>
            {
                ["dsh-sdk-minimal"] = "- insert:\n    - id: a\n      name: '@dsh/a'\n",
                ["dsh-base"] = "- insert:\n    - id: b\n      name: '@dsh/b'\n",
                ["dsh-headless"] = "- insert:\n    - id: h\n      name: '@dsh/h'\n"
            };

            var store = new ProfileStore(tempHome, bundles);
            store.InitializeFromDefault("custom", "sdk-minimal");
            var staleFile = Path.Combine(tempHome, "profiles", "custom", "stale.txt");
            File.WriteAllText(staleFile, "old");

            var layers = store.CollectLayers("custom", defaultOnly: true, [], "headless");
            Assert.False(File.Exists(staleFile));
            Assert.Equal(["dsh-base", "dsh-headless"], layers.Select(l => l.Label).ToArray());

            Assert.Throws<ArgumentException>(() => store.InitializeFromDefault("web", "headless"));
            Assert.Throws<DirectoryNotFoundException>(() => store.CollectLayers("does-not-exist", defaultOnly: false, [], null));

            File.WriteAllText(Path.Combine(tempHome, "profiles", "custom", "profile.json"), "{ not valid json");
            Assert.Throws<FormatException>(() => store.CollectLayers("custom", defaultOnly: false, [], null));
        }
        finally
        {
            if (Directory.Exists(tempHome)) Directory.Delete(tempHome, recursive: true);
        }
    }
}
