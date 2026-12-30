using Cordis.Net;
using Xunit;

namespace Cordis.Net.Tests;

public sealed class CordisKernelTests
{
    private sealed class AuditService(HarnessContext defCtx) : HarnessService(defCtx)
    {
        public List<string> Entries { get; } = [];
        public void Record(string msg) => Entries.Add(msg);
    }

    private sealed class ToolRegistryService(HarnessContext defCtx) : HarnessService(defCtx)
    {
        public static readonly ServiceKey<AuditService> AuditKey = new("audit");
        private readonly HashSet<string> _tools = [];
        public bool IsAlive { get; private set; } = true;

        public IReadOnlyCollection<string> Tools => _tools;

        public EffectHandle RegisterTool(string name)
        {
            DefContext.Get(AuditKey).Record($"register:{name}");
            _tools.Add(name);

            return UseContext.Effect(() =>
            {
                _tools.Remove(name);
                DefContext.Get(AuditKey).Record($"unregister:{name}");
            }, $"tool:{name}");
        }

        public void MarkDead() => IsAlive = false;
    }

    private sealed class ConfigurablePlugin(string name, Func<object?, HarnessContext, ValueTask> onApply) : IPlugin
    {
        public string Name { get; } = name;
        public ValueTask ApplyAsync(HarnessContext ctx, object? config) => onApply(config, ctx);
    }

    [Fact]
    public async Task ReactiveLifecycle_PendingToActiveAndReloadOnProviderSwap()
    {
        var root = new HarnessContext();
        var counterKey = new ServiceKey<string>("greeting");
        var seen = new List<string>();

        var consumer = root.Plugin("consumer", ["greeting"], ctx =>
        {
            seen.Add($"mounted:{ctx.Get(counterKey)}");
            ctx.Effect(() => seen.Add("unmounted"));
        });

        await consumer.AwaitAsync();
        Assert.Equal(FiberState.Pending, consumer.State);
        Assert.Empty(seen);

        var provider1 = root.Plugin("provider-1", [], ctx => ctx.Provide(counterKey, "v1"));
        await provider1.AwaitAsync();
        await consumer.AwaitAsync();

        Assert.Equal(FiberState.Active, consumer.State);
        Assert.Equal(["mounted:v1"], seen);

        await provider1.DisposeAsync();
        await consumer.AwaitAsync();

        Assert.Equal(FiberState.Pending, consumer.State);
        Assert.Equal(["mounted:v1", "unmounted"], seen);

        var provider2 = root.Plugin("provider-2", [], ctx => ctx.Provide(counterKey, "v2"));
        await provider2.AwaitAsync();
        await consumer.AwaitAsync();

        Assert.Equal(FiberState.Active, consumer.State);
        Assert.Equal(["mounted:v1", "unmounted", "mounted:v2"], seen);
    }

    [Fact]
    public async Task DependencyOrderedTeardown_DependentCleansUpWhileProviderStillAlive()
    {
        var root = new HarnessContext();
        var auditKey = ToolRegistryService.AuditKey;
        var toolsKey = new ServiceKey<ToolRegistryService>("tools");
        var order = new List<string>();

        await root.Plugin("audit-provider", [], ctx => ctx.Provide(auditKey, new AuditService(ctx))).AwaitAsync();

        var toolsProvider = root.Plugin("tools-provider", ["audit"], ctx =>
        {
            var svc = new ToolRegistryService(ctx);
            ctx.Provide(toolsKey, svc);
            ctx.Effect(() =>
            {
                order.Add("provider:dispose");
                svc.MarkDead();
            });
        });
        await toolsProvider.AwaitAsync();

        var consumer = root.Plugin("tool-user", ["tools"], ctx =>
        {
            var tools = ctx.Get(toolsKey);
            tools.RegisterTool("bash");
            ctx.Effect(async () =>
            {
                await Task.Delay(20);
                order.Add(tools.IsAlive ? "dependent:saw-alive-provider" : "dependent:saw-DEAD-provider");
            });
        });
        await consumer.AwaitAsync();

        await toolsProvider.DisposeAsync();

        Assert.Equal(["dependent:saw-alive-provider", "provider:dispose"], order);
    }

    [Fact]
    public async Task TwoSiteContext_ServiceUsesDefContextForDepsAndUseContextForEffects()
    {
        var root = new HarnessContext();
        var auditKey = ToolRegistryService.AuditKey;
        var toolsKey = new ServiceKey<ToolRegistryService>("tools");

        var audit = new AuditService(root);
        await root.Plugin("audit-provider", [], ctx => ctx.Provide(auditKey, audit)).AwaitAsync();
        await root.Plugin("tools-provider", ["audit"], ctx => ctx.Provide(toolsKey, new ToolRegistryService(ctx))).AwaitAsync();

        var pluginB = root.Plugin("plugin-b", ["tools"], ctx =>
        {
            ctx.Get(toolsKey).RegisterTool("grep");
        });
        await pluginB.AwaitAsync();

        var tools = root.Get(toolsKey);
        Assert.Contains("grep", tools.Tools);

        await pluginB.DisposeAsync();

        Assert.DoesNotContain("grep", tools.Tools);
        Assert.Equal(["register:grep", "unregister:grep"], audit.Entries);
    }

    [Fact]
    public async Task PluginFiber_FailurePreservesFailedStateRollsBackEffectsAndRecoversOnUpdate()
    {
        var root = new HarnessContext();
        var log = new List<string>();

        var plugin = new ConfigurablePlugin("flaky", (cfg, ctx) =>
        {
            ctx.Effect(() => log.Add("rolled-back"));
            if (cfg is false)
                throw new InvalidOperationException("bad config");
            log.Add($"active:{cfg}");
            return ValueTask.CompletedTask;
        });

        var fiber = root.Plugin(plugin, false);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => fiber.AwaitAsync());
        Assert.Equal("bad config", ex.Message);
        Assert.Equal(FiberState.Failed, fiber.State);
        Assert.Equal(["rolled-back"], log);

        await fiber.UpdateAsync(true);
        Assert.Equal(FiberState.Active, fiber.State);
        Assert.Equal(["rolled-back", "active:True"], log);
    }

    [Fact]
    public async Task IsolationScope_SeparatesServicesAndEnforcesStrictInjection()
    {
        var root = new HarnessContext();
        var key = new ServiceKey<string>("db");

        var isoA = root.Isolate("db");
        var isoB = root.Isolate("db");

        await isoA.Plugin("prov-a", [], ctx => ctx.Provide(key, "db-A")).AwaitAsync();
        await isoB.Plugin("prov-b", [], ctx => ctx.Provide(key, "db-B")).AwaitAsync();

        string? seenA = null;
        string? seenB = null;
        await isoA.Plugin("user-a", ["db"], ctx => seenA = ctx.Get(key)).AwaitAsync();
        await isoB.Plugin("user-b", ["db"], ctx => seenB = ctx.Get(key)).AwaitAsync();

        Assert.Equal("db-A", seenA);
        Assert.Equal("db-B", seenB);

        var unauthorized = root.Plugin("no-inject", [], ctx => _ = ctx.Get(key));
        var ex = await Assert.ThrowsAsync<CordisException>(() => unauthorized.AwaitAsync());
        Assert.Equal(CordisErrorCode.MissingInjection, ex.Code);
    }

    [Fact]
    public async Task EffectTransactionAsync_RollsBackPartiallyRegisteredStepsOnError()
    {
        var root = new HarnessContext();
        var log = new List<string>();

        var fiber = root.Plugin("tx-plugin", [], async ctx =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await ctx.EffectTransactionAsync(tx =>
                {
                    tx.Add(() => log.Add("undo-1"));
                    tx.Add(() => log.Add("undo-2"));
                    throw new InvalidOperationException("abort");
                });
            });
        });

        await fiber.AwaitAsync();
        Assert.Equal(FiberState.Active, fiber.State);
        Assert.Equal(["undo-2", "undo-1"], log);
    }
}
