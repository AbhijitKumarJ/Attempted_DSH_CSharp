using System.IO.Pipelines;
using Cordis.Net;
using Cordis.Net.Loader;
using Dsh.Sdk.Protocol;

namespace Dsh.Sdk.Server;

public sealed record SdkJsonRpcServerConfig(
    bool MaxTokensAsSuccess = true,
    Stream? Input = null,
    Stream? Output = null,
    PipeReader? PipeReader = null,
    PipeWriter? PipeWriter = null,
    Func<Task>? WaitForTreeSettlementAsync = null,
    Action<int>? Exit = null);

public sealed class SdkJsonRpcServerPlugin(
    Func<Task>? waitForTreeSettlementAsync = null,
    Action<int>? onExit = null) : IPlugin
{
    public string Name => "sdk-jsonrpc-server";
    public IReadOnlyList<string> Inject => ["agents"];

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        var cfg = ParseConfig(ctx, config, waitForTreeSettlementAsync, onExit);

        var transport = cfg.PipeReader is not null && cfg.PipeWriter is not null
            ? new JsonRpcLineTransport(cfg.PipeReader, cfg.PipeWriter)
            : new JsonRpcLineTransport(
                cfg.Input ?? Console.OpenStandardInput(),
                cfg.Output ?? Console.OpenStandardOutput());

        var server = new HarnessSdkJsonRpcServer(ctx, transport, new HarnessSdkJsonRpcServerOptions(cfg.MaxTokensAsSuccess));
        ctx.Provide(SdkServerSeamKeys.SdkSessionActivation, new SdkActivationMarker(Ready: true));

        Task? exitTask = null;
        var exitLock = new Lock();

        Task DisposeAndExitAsync()
        {
            lock (exitLock)
            {
                exitTask ??= Task.Run(async () =>
                {
                    try { await transport.FlushAsync().ConfigureAwait(false); } catch { }
                    try { await ctx.Root.Fiber.DisposeAsync().ConfigureAwait(false); } catch { }
                    (cfg.Exit ?? Environment.Exit)(0);
                });
                return exitTask;
            }
        }

        transport.OnRequest(async (method, parameters, ct) =>
        {
            // initialize is the runtime-readiness boundary: await full plugin tree settlement first.
            if (method == SdkMethods.Initialize && cfg.WaitForTreeSettlementAsync is not null)
                await cfg.WaitForTreeSettlementAsync().ConfigureAwait(false);

            return await server.HandleRequestAsync(method, parameters, ct).ConfigureAwait(false);
        });

        transport.OnResponseSent(method =>
        {
            if (method == SdkMethods.Shutdown)
                _ = DisposeAndExitAsync();
        });

        transport.OnClosed(err => { _ = DisposeAndExitAsync(); });

        transport.Start();

        ctx.Effect(async () =>
        {
            await server.ShutdownAsync().ConfigureAwait(false);
            await transport.CloseAsync().ConfigureAwait(false);
        }, "jsonrpc.serve");

        return ValueTask.CompletedTask;
    }

    private static SdkJsonRpcServerConfig ParseConfig(
        HarnessContext ctx,
        object? config,
        Func<Task>? hostWaitForTree,
        Action<int>? hostExit)
    {
        if (config is SdkJsonRpcServerConfig typed)
        {
            return typed with
            {
                WaitForTreeSettlementAsync = typed.WaitForTreeSettlementAsync ?? hostWaitForTree,
                Exit = typed.Exit ?? hostExit
            };
        }

        var maxTokensAsSuccess = true;
        Stream? input = null;
        Stream? output = null;
        PipeReader? pipeReader = null;
        PipeWriter? pipeWriter = null;
        Func<Task>? waitForTree = null;
        Action<int>? exit = null;

        if (config is IReadOnlyDictionary<string, object?> map)
        {
            if (map.TryGetValue("maxTokensAsSuccess", out var m) && m is bool b)
                maxTokensAsSuccess = b;
            if (map.TryGetValue("input", out var i) && i is Stream inStream)
                input = inStream;
            if (map.TryGetValue("output", out var o) && o is Stream outStream)
                output = outStream;
            if (map.TryGetValue("pipeReader", out var pr) && pr is PipeReader reader)
                pipeReader = reader;
            if (map.TryGetValue("pipeWriter", out var pw) && pw is PipeWriter writer)
                pipeWriter = writer;
            if (map.TryGetValue("waitForTreeSettlementAsync", out var wt) && wt is Func<Task> waitFn)
                waitForTree = waitFn;
            if (map.TryGetValue("exit", out var ex) && ex is Action<int> exitFn)
                exit = exitFn;
        }

        waitForTree ??= hostWaitForTree;
        if (waitForTree is null && ctx.TryGet(CordisLoader.ServiceKey, out var loader))
            waitForTree = () => loader.AwaitAndAuditAsync();

        exit ??= hostExit;

        return new SdkJsonRpcServerConfig(
            MaxTokensAsSuccess: maxTokensAsSuccess,
            Input: input,
            Output: output,
            PipeReader: pipeReader,
            PipeWriter: pipeWriter,
            WaitForTreeSettlementAsync: waitForTree,
            Exit: exit);
    }
}
