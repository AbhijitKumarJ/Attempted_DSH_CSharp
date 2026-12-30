using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;

namespace Dsh.Sdk.Client;

public sealed class DeepSeekHarness : IAsyncDisposable
{
    private readonly DeepSeekHarnessOptions _options;
    private readonly Func<HarnessClient> _clientFactory;
    private readonly string _cwd;
    private readonly Lock _gate = new();

    private HarnessClient _client;
    private Task? _initializedTask;
    private bool _closed;

    public HarnessClient Client
    {
        get { lock (_gate) { return _client; } }
    }

    public DeepSeekHarness(DeepSeekHarnessOptions? options = null, Func<HarnessClient>? clientFactory = null)
    {
        _options = options ?? new DeepSeekHarnessOptions();
        _clientFactory = clientFactory ?? (() => new HarnessClient(_options.ClientOptions));
        _client = _clientFactory();
        _cwd = Path.GetFullPath(_options.Cwd ?? _options.ClientOptions?.ProcessCwd ?? Directory.GetCurrentDirectory());
    }

    public Task StartAsync(CancellationToken ct = default)
    {
        lock (_gate)
        {
            if (_closed) throw new ObjectDisposedException(nameof(DeepSeekHarness));
            _initializedTask ??= InitializeInternalAsync(_client, ct);
            return _initializedTask;
        }
    }

    public HarnessSession Session(string? sessionId = null) =>
        new(this, sessionId ?? $"sess_{Guid.NewGuid():N}");

    public async Task CloseAsync()
    {
        HarnessClient clientToClose;
        lock (_gate)
        {
            _closed = true;
            clientToClose = _client;
        }
        await clientToClose.CloseAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);

    private async Task InitializeInternalAsync(HarnessClient client, CancellationToken ct)
    {
        try
        {
            await client.InitializeAsync(new InitializeParams(
                Cwd: _cwd,
                Provider: _options.Provider,
                Model: _options.Model,
                ApprovalRequests: _options.ApprovalRequests,
                ReasoningEffort: _options.ReasoningEffort,
                MaxTokens: _options.MaxTokens), ct).ConfigureAwait(false);
        }
        catch (Exception initError)
        {
            try
            {
                await client.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception cleanupError)
            {
                // Retain failed client rather than spawning beside an unproved process.
                throw new AggregateException("SDK initialization and teardown both failed.", initError, cleanupError);
            }

            // Cleanup succeeded: replace _client and clear _initializedTask atomically under one lock
            // so concurrent StartAsync callers never reuse the dying client mid-close.
            lock (_gate)
            {
                if (!_closed)
                {
                    _client = _clientFactory();
                    _initializedTask = null;
                }
            }
            throw;
        }
    }
}

public sealed class HarnessSession(DeepSeekHarness harness, string id)
{
    public string Id { get; } = id;

    public async Task<string> GetWorkingDirectoryAsync(CancellationToken ct = default)
    {
        await harness.StartAsync(ct).ConfigureAwait(false);
        return await harness.Client.GetWorkingDirectoryAsync(Id, ct).ConfigureAwait(false);
    }

    public async Task<string> SetWorkingDirectoryAsync(string directory, CancellationToken ct = default)
    {
        await harness.StartAsync(ct).ConfigureAwait(false);
        return await harness.Client.SetWorkingDirectoryAsync(Id, directory, ct).ConfigureAwait(false);
    }

    public async Task ResumeAsync(CancellationToken ct = default)
    {
        await harness.StartAsync(ct).ConfigureAwait(false);
        await harness.Client.ResumeAsync(Id, ct).ConfigureAwait(false);
    }

    public Task<RunResult> RunAsync(string prompt, CancellationToken ct = default) =>
        RunAsync([LosslessJson.SerializeToElement<ContentBlock>(new TextBlock(prompt))], ct);

    public async Task<RunResult> RunAsync(IReadOnlyList<JsonElement> contentBlocks, CancellationToken ct = default)
    {
        await harness.StartAsync(ct).ConfigureAwait(false);

        // Subscribe BEFORE submitting session/prompt so fast events and idle transitions are never missed.
        var client = harness.Client;
        await using var sub = client.SubscribeSessionTree(Id);
        var receipt = await client.PromptAsync(new SessionPromptParams(Id, contentBlocks), ct).ConfigureAwait(false);

        var events = new List<SessionEvent>();
        var finalText = string.Empty;
        TurnEndReason? lastTurnEnd = null;
        var sawRunning = false;

        await foreach (var note in sub.ReadAllAsync(ct).ConfigureAwait(false))
        {
            if (note.Method == SdkMethods.SessionEvent && note.Params is { } evEl)
            {
                var payload = evEl.Deserialize(LosslessJson.GetRequiredTypeInfo<SessionEventNotification>());
                if (payload is null) continue;

                events.Add(payload.Event);
                if (payload.SessionId == Id)
                {
                    if (payload.Event.Type == SessionEventTypes.AssistantMessage)
                    {
                        var am = LosslessJson.Deserialize<AssistantMessageEventData>(payload.Event.Data).Message;
                        var text = string.Join("", am.Content.OfType<TextBlock>().Select(b => b.Text));
                        if (!string.IsNullOrEmpty(text)) finalText = text;
                    }
                    else if (payload.Event.Type == SessionEventTypes.TurnEnd)
                    {
                        lastTurnEnd = LosslessJson.Deserialize<TurnEndData>(payload.Event.Data).Reason;
                    }
                }
            }
            else if (note.Method == SdkMethods.SessionStatus && note.Params is { } statusEl)
            {
                var payload = statusEl.Deserialize(LosslessJson.GetRequiredTypeInfo<SessionStatusNotification>());
                if (payload?.SessionId != Id) continue;

                if (payload.Status == "running") sawRunning = true;
                else if (payload.Status == "idle" && (sawRunning || lastTurnEnd is not null))
                    break;
            }
        }

        return new RunResult(Id, receipt.MessageId, finalText, lastTurnEnd, events);
    }
}
