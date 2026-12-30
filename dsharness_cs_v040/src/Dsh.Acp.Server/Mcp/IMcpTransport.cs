using System.Text.Json;

namespace Dsh.Acp.Server.Mcp;

public interface IMcpTransport : IAsyncDisposable
{
    event Action<string, JsonElement?>? NotificationReceived;

    Task<TResult> RequestAsync<TParams, TResult>(
        string method,
        TParams? parameters,
        CancellationToken ct);

    ValueTask NotifyAsync<TParams>(
        string method,
        TParams? parameters,
        CancellationToken ct = default);
}
