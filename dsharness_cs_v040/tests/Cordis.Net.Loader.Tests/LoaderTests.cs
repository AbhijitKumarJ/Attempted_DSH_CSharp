using Cordis.Net;
using Cordis.Net.Loader;
using Xunit;

namespace Cordis.Net.Loader.Tests;

public sealed class LoaderTests
{
    private sealed class CapturingPlugin(string name, Action<object?> onApply) : IPlugin
    {
        public string Name { get; } = name;
        public ValueTask ApplyAsync(HarnessContext ctx, object? config)
        {
            onApply(config);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeWebStartup(int port) : IExpressionServiceReader
    {
        public object? ReadProperty(string propertyName) => propertyName == "port" ? port : null;
    }

    [Fact]
    public void ProfileComposer_ReplacesWholeConfigAndTracksProvenance()
    {
        var baseYaml = """
            - insert:
                - id: tool-fs
                  name: '@dsh/tool-fs'
                  config:
                    read: true
                    applyPatch: true
            """;

        var overlayYaml = """
            - id: tool-fs
              config:
                applyPatch: false
            - id: nonexistent
              disabled: true
            """;

        var composed = ProfileComposer.Compose([
            new PatchLayer("dsh-base", YamlPatchParser.Parse(baseYaml, "dsh-base")),
            new PatchLayer("ptc.yml", YamlPatchParser.Parse(overlayYaml, "ptc.yml"))
        ]);

        Assert.Single(composed.Rows);
        var config = Assert.IsType<ConfigMap>(composed.Rows[0].Config);

        Assert.False(config.Entries.ContainsKey("read"));
        Assert.Equal(new ConfigBool(false), config.Entries["applyPatch"]);
        Assert.Equal(["ptc.yml"], composed.Rows[0].PatchedBy);
        Assert.Single(composed.Warnings);
    }

    [Fact]
    public void ProfileComposer_WarnsOnNonInsertEntryWithoutId()
    {
        var yaml = """
            - config:
                foo: bar
            """;

        var composed = ProfileComposer.Compose([
            new PatchLayer("bad-layer", YamlPatchParser.Parse(yaml, "bad-layer"))
        ]);

        Assert.Empty(composed.Rows);
        Assert.Single(composed.Warnings);
    }

    [Fact]
    public void RenderDump_KeepsExpressionsUnevaluatedAndPrintsSourceComments()
    {
        var yaml = """
            - insert:
                - id: llm-deepseek
                  name: '@dsh/llm-deepseek'
                  config:
                    apiKey: !env DEEPSEEK_API_KEY
                    window: !!js Number(process.env.DSH_CONTEXT_WINDOW ?? 1000000)
            """;

        var tree = ProfileComposer.Compose([
            new PatchLayer("dsh-sdk-minimal", YamlPatchParser.Parse(yaml, "dsh-sdk-minimal"))
        ]);

        var dump = ProfileComposer.RenderDump(tree, "sdk-minimal", defaultOnly: true);

        Assert.Contains("# source: dsh-sdk-minimal", dump);
        Assert.Contains("apiKey: !env DEEPSEEK_API_KEY", dump);
        Assert.Contains("window: !!js Number(process.env.DSH_CONTEXT_WINDOW ?? 1000000)", dump);

        var emptyDump = ProfileComposer.RenderDump(new ComposedTree([], []), "empty", defaultOnly: false);
        Assert.Contains("[]", emptyDump);

        var platformYaml = """
            - insert:
                - id: shell-pwsh
                  name: '@dsh/tool-pwsh'
                  disabled: !platform '!win32'
            """;
        var platformTree = ProfileComposer.Compose([
            new PatchLayer("sdk", YamlPatchParser.Parse(platformYaml, "sdk"))
        ]);
        var platformDump = ProfileComposer.RenderDump(platformTree, "sdk-minimal", defaultOnly: true);
        Assert.Contains("disabled: !platform '!win32'", platformDump);
        var reparsed = YamlPatchParser.Parse(platformDump, "roundtrip");
        Assert.Single(reparsed);
    }

    [Fact]
    public void ExpressionEvaluator_SupportsEnvPathPlatformCwdCtxAndJsFallbacks()
    {
        var evalCtx = new ExpressionEvalContext(
            DshHome: "/home/test/.dsh",
            WorkingDirectory: "/repo",
            Environment: new Dictionary<string, string>
            {
                ["DSH_KEY"] = "secret",
                ["DSH_EMPTY"] = ""
            },
            ResolveService: name => name == "webStartup" ? new FakeWebStartup(9090) : null);

        Assert.Equal("secret", ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!env", "DSH_KEY"), evalCtx));
        Assert.Equal("fallback", ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!env", "MISSING ?? 'fallback'"), evalCtx));
        Assert.Equal(Path.Combine("/home/test/.dsh", "sessions"), ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!path", "sessions"), evalCtx));
        Assert.Equal("/repo", ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!cwd", ""), evalCtx));
        Assert.Equal(9090, ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!ctx", "webStartup.port ?? 3080"), evalCtx));

        Assert.Equal(1000000d, ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!!js", "Number(process.env.DSH_CONTEXT_WINDOW ?? 1000000)"), evalCtx));
        Assert.Equal("or-fallback", ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!!js", "process.env.DSH_EMPTY || 'or-fallback'"), evalCtx));
        Assert.Equal(evalCtx.Platform == "win32", ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!!js", "process.platform === 'win32'"), evalCtx));
        Assert.Equal(evalCtx.Platform != "win32", ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!platform", "!win32"), evalCtx));
    }

    [Fact]
    public void ExpressionEvaluator_RejectsUnsupportedJsSyntax_HandlesDanglingQuote_AndComparesNumericTypes()
    {
        var evalCtx = new ExpressionEvalContext(
            DshHome: "/home/test/.dsh",
            WorkingDirectory: "/repo",
            Environment: new Dictionary<string, string>(),
            ResolveService: name => name == "webStartup" ? new FakeWebStartup(9090) : null);

        Assert.Throws<NotSupportedException>(() =>
            ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!!js", "Math.max(1, 2)"), evalCtx));
        Assert.Throws<NotSupportedException>(() =>
            ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!!js", "'"), evalCtx));
        Assert.Equal(true, ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!!js", "ctx.webStartup.port === 9090"), evalCtx));
        Assert.Equal(false, ExpressionEvaluator.EvaluateExpression(new ConfigExpression("!!js", "ctx.webStartup.port !== 9090"), evalCtx));
    }

    [Fact]
    public async Task CordisLoader_WaitsForInjectedServiceBeforeEvaluatingExpressions()
    {
        var yaml = """
            - insert:
                - id: webserver
                  name: '@dsh/webserver'
                  inject: [webStartup]
                  config:
                    port: !ctx webStartup.port ?? 3080
                    mode: !env DSH_MODE ?? 'dev'
            """;

        var composed = ProfileComposer.Compose([
            new PatchLayer("web-app", YamlPatchParser.Parse(yaml, "web-app"))
        ]);

        Dictionary<string, object?>? receivedConfig = null;
        var catalog = new PluginCatalog()
            .Register("@dsh/webserver", () => new CapturingPlugin("webserver", cfg => receivedConfig = cfg as Dictionary<string, object?>));

        var root = new HarnessContext();
        var evalCtx = new ExpressionEvalContext(
            DshHome: "/tmp/dsh",
            WorkingDirectory: "/workspace",
            Environment: new Dictionary<string, string> { ["DSH_MODE"] = "prod" },
            ResolveService: name => root.Get(new ServiceKey<object>(name)));

        var loader = new CordisLoader(root, catalog, evalCtx);
        var fibers = loader.MountTree(composed);

        await fibers[0].AwaitAsync();
        Assert.Equal(FiberState.Pending, fibers[0].State);
        Assert.Null(receivedConfig);

        var startupFiber = root.Plugin("web-startup", [], ctx =>
            ctx.Provide(new ServiceKey<object>("webStartup"), new FakeWebStartup(8080)));

        await startupFiber.AwaitAsync();
        await loader.AwaitAndAuditAsync();

        Assert.Equal(FiberState.Active, fibers[0].State);
        Assert.NotNull(receivedConfig);
        Assert.Equal(8080, receivedConfig!["port"]);
        Assert.Equal("prod", receivedConfig["mode"]);
    }

    [Fact]
    public async Task CordisLoader_SkipsStaticDisabledAndResolvesTransitiveChains()
    {
        var yaml = """
            - insert:
                - id: skipped
                  name: '@dsh/unregistered-disabled'
                  disabled: true
                - id: svc-c
                  name: '@dsh/svc-c'
                  inject: [svcB]
                - id: svc-b
                  name: '@dsh/svc-b'
                  inject: [svcA]
                - id: svc-a
                  name: '@dsh/svc-a'
            """;

        var composed = ProfileComposer.Compose([new PatchLayer("chain", YamlPatchParser.Parse(yaml, "chain"))]);
        var order = new List<string>();

        var catalog = new PluginCatalog()
            .Register("@dsh/svc-a", () => new DelegatePlugin("svc-a", [], (ctx, _) =>
            {
                order.Add("a");
                ctx.Provide(new ServiceKey<object>("svcA"), "A");
                return ValueTask.CompletedTask;
            }))
            .Register("@dsh/svc-b", () => new DelegatePlugin("svc-b", [], (ctx, _) =>
            {
                order.Add("b");
                ctx.Provide(new ServiceKey<object>("svcB"), "B");
                return ValueTask.CompletedTask;
            }))
            .Register("@dsh/svc-c", () => new DelegatePlugin("svc-c", [], (ctx, _) =>
            {
                order.Add("c");
                return ValueTask.CompletedTask;
            }));

        var root = new HarnessContext();
        var evalCtx = new ExpressionEvalContext("/tmp", "/ws", new Dictionary<string, string>(), _ => null);
        var loader = new CordisLoader(root, catalog, evalCtx);

        var mounted = loader.MountTree(composed);
        Assert.Equal(3, mounted.Count); // static disabled row skipped without touching catalog
        await loader.AwaitAndAuditAsync();

        Assert.All(mounted, f => Assert.Equal(FiberState.Active, f.State));
        Assert.Equal(["a", "b", "c"], order);
    }

    [Fact]
    public async Task CordisLoader_ThrowsStartupExceptionWithFailedAndPendingDiagnostics()
    {
        var yaml = """
            - insert:
                - id: failing
                  name: '@dsh/fail'
                - id: blocked
                  name: '@dsh/blocked'
                  inject: [neverProvided]
            """;

        var composed = ProfileComposer.Compose([new PatchLayer("diag", YamlPatchParser.Parse(yaml, "diag"))]);
        var catalog = new PluginCatalog()
            .Register("@dsh/fail", () => new DelegatePlugin("fail", [], (_, _) => throw new InvalidOperationException("crash")))
            .Register("@dsh/blocked", () => new DelegatePlugin("blocked", [], (_, _) => ValueTask.CompletedTask));

        var root = new HarnessContext();
        var evalCtx = new ExpressionEvalContext("/tmp", "/ws", new Dictionary<string, string>(), _ => null);
        var loader = new CordisLoader(root, catalog, evalCtx);

        loader.MountTree(composed);
        var ex = await Assert.ThrowsAsync<StartupException>(() => loader.AwaitAndAuditAsync());

        Assert.Single(ex.Report.Failed);
        Assert.Equal("failing", ex.Report.Failed[0].FiberName);
        Assert.Single(ex.Report.Pending);
        Assert.Equal("blocked", ex.Report.Pending[0].FiberName);
        Assert.Equal(["neverProvided"], ex.Report.Pending[0].MissingServices);
    }

    [Fact]
    public void PluginCatalog_ThrowsKeyNotFoundForUnknownSpecifier()
    {
        var catalog = new PluginCatalog();
        Assert.Throws<KeyNotFoundException>(() => catalog.Resolve("@dsh/missing"));
    }
}
