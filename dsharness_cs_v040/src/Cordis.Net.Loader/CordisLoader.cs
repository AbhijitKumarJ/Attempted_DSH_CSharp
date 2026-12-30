using Cordis.Net;

namespace Cordis.Net.Loader;

public sealed record StartupDiagnosticsReport(
    IReadOnlyList<(string FiberName, Exception Error)> Failed,
    IReadOnlyList<(string FiberName, IReadOnlyList<string> MissingServices)> Pending);

public sealed class StartupException(string message, StartupDiagnosticsReport report) : Exception(message)
{
    public StartupDiagnosticsReport Report { get; } = report;
}

public sealed class CordisLoader
{
    public static readonly ServiceKey<CordisLoader> ServiceKey = new("loader");

    private readonly HarnessContext _root;
    private readonly PluginCatalog _catalog;
    private readonly ExpressionEvalContext _baseEval;
    private readonly List<PluginFiber> _mounted = [];

    public CordisLoader(HarnessContext root, PluginCatalog catalog, ExpressionEvalContext baseEval)
    {
        _root = root;
        _catalog = catalog;
        _baseEval = baseEval;
    }

    public IReadOnlyList<PluginFiber> MountTree(ComposedTree tree)
    {
        foreach (var row in tree.Rows)
        {
            if (row.Disabled is ConfigBool { Value: true })
                continue;

            var targetPlugin = _catalog.Resolve(row.Name);
            var wrapper = new RowMountPlugin(row, targetPlugin, _baseEval);
            var fiber = _root.Plugin(wrapper);
            _mounted.Add(fiber);
        }

        return _mounted;
    }

    /// <summary>
    /// Awaits all fiber transitions until settled, then audits for failed or still-pending fibers.
    /// </summary>
    public async Task AwaitAndAuditAsync()
    {
        var failedByFiber = new Dictionary<PluginFiber, Exception>();

        // ADR-006: loop until a full pass observes no transitioning fibers and no state/count changes.
        while (true)
        {
            var before = _root.GetAllFibers();
            var beforeStates = before.ToDictionary(f => f, f => f.State);
            var sawTransition = false;

            foreach (var fiber in before)
            {
                if (fiber.State is FiberState.Loading or FiberState.Unloading)
                    sawTransition = true;

                try
                {
                    await fiber.AwaitAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    failedByFiber.TryAdd(fiber, ex);
                }
            }

            var after = _root.GetAllFibers();
            var changed = sawTransition || after.Count != before.Count;
            if (!changed)
            {
                foreach (var fiber in after)
                {
                    if (fiber.State is FiberState.Loading or FiberState.Unloading
                        || !beforeStates.TryGetValue(fiber, out var prev)
                        || prev != fiber.State)
                    {
                        changed = true;
                        break;
                    }
                }
            }

            if (!changed)
                break;
        }

        var failed = failedByFiber
            .Where(kv => kv.Key.Parent?.Fiber is not { } parent
                || !failedByFiber.TryGetValue(parent, out var parentErr)
                || !ReferenceEquals(parentErr, kv.Value))
            .Select(kv => (kv.Key.Name, kv.Value))
            .ToList();

        var pending = new List<(string, IReadOnlyList<string>)>();
        foreach (var fiber in _root.GetAllFibers())
        {
            if (fiber.State != FiberState.Pending) continue;

            var missing = new List<string>();
            foreach (var dep in fiber.Inject)
            {
                try
                {
                    _ = _root.Get(new ServiceKey<object>(dep));
                }
                catch (CordisException)
                {
                    missing.Add(dep);
                }
            }
            pending.Add((fiber.Name, missing));
        }

        if (failed.Count > 0)
        {
            throw new StartupException(
                $"Profile boot failed with {failed.Count} failed plugin(s) and {pending.Count} pending plugin(s).",
                new StartupDiagnosticsReport(failed, pending));
        }
    }

    private sealed class RowMountPlugin(
        PluginRow row,
        IPlugin inner,
        ExpressionEvalContext baseEval) : IPlugin
    {
        public string Name => row.Id ?? row.Name;
        public IReadOnlyList<string> Inject => row.Inject;

        public async ValueTask ApplyAsync(HarnessContext ctx, object? _)
        {
            var evalCtx = baseEval with
            {
                ResolveService = name => ctx.Get(new ServiceKey<object>(name))
            };

            if (ExpressionEvaluator.EvaluateDisabled(row.Disabled, evalCtx))
                return;

            var resolvedConfig = ExpressionEvaluator.EvaluateValue(row.Config, evalCtx);
            var childFiber = ctx.Plugin(inner, resolvedConfig);
            await childFiber.AwaitAsync().ConfigureAwait(false);
        }
    }
}
