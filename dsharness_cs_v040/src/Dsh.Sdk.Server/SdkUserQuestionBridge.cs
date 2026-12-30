using System.Collections.Concurrent;
using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;

namespace Dsh.Sdk.Server;

internal sealed class SdkUserQuestionBridge(IJsonRpcTransportPeer transport, CancellationToken lifetimeToken)
{
    private readonly ConcurrentDictionary<string, string> _inflight = new(StringComparer.Ordinal);
    public volatile bool Enabled;

    public async Task<SdkUserQuestionResult> AskHostAsync(
        string sessionId,
        IReadOnlyList<SdkUserQuestionItem> questions,
        CancellationToken callToken)
    {
        var requestId = $"uq_{Guid.NewGuid():N}";
        _inflight[requestId] = sessionId;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(callToken, lifetimeToken);
        using var cancelReg = linked.Token.Register(() =>
        {
            if (_inflight.TryRemove(requestId, out var sid))
            {
                transport.Notify(
                    SdkMethods.UserQuestionCancelled,
                    new SdkUserQuestionCancelled(requestId, sid));
            }
        });

        try
        {
            var raw = await transport.RequestAsync(
                SdkMethods.UserQuestionAsk,
                new SdkUserQuestionRequest(requestId, sessionId, questions),
                linked.Token).ConfigureAwait(false);

            _inflight.TryRemove(requestId, out _);
            return ParseHostAnswer(raw);
        }
        catch (OperationCanceledException ex)
        {
            throw new HarnessException("User question aborted before host replied.", "ASK_ABORTED", ex);
        }
        catch (HarnessException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new HarnessException($"User question host RPC failed: {ex.Message}", "PROVIDER_ERROR", ex);
        }
        finally
        {
            _inflight.TryRemove(requestId, out _);
        }
    }

    public void Close()
    {
        Enabled = false;
        foreach (var (reqId, sid) in _inflight.ToArray())
        {
            if (_inflight.TryRemove(reqId, out _))
                transport.Notify(SdkMethods.UserQuestionCancelled, new SdkUserQuestionCancelled(reqId, sid));
        }
    }

    private static SdkUserQuestionResult ParseHostAnswer(JsonElement? raw)
    {
        if (raw is null || raw.Value.ValueKind != JsonValueKind.Object)
            throw new HarnessException("Host returned invalid user-question result.", "PROVIDER_ERROR");

        var parsed = raw.Value.Deserialize(LosslessJson.GetRequiredTypeInfo<SdkUserQuestionResult>())
            ?? throw new HarnessException("Host returned null user-question result.", "PROVIDER_ERROR");

        if (parsed.Cancelled == true)
            return new SdkUserQuestionResult(Cancelled: true);

        if (parsed.Answers is null)
            throw new HarnessException(
                "Host user-question result must contain either 'answers' or 'cancelled: true'.",
                "PROVIDER_ERROR");

        return parsed;
    }
}
