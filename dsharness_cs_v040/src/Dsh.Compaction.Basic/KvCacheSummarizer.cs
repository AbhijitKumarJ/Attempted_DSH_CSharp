using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Compaction.Basic;

public sealed record SummarizationInput(
    IReadOnlyList<Message> Messages,
    IReadOnlyList<ToolSchema>? Tools);

public sealed record SummaryResult(
    IReadOnlyList<ContentBlock> Summary,
    IReadOnlyList<ContentBlock> RawOutput,
    string Provider,
    string Model,
    int? MaxTokens,
    TokenUsage? Usage,
    bool LlmStreamCall);

public static class KvCacheSummarizer
{
    public const string CompactionInstruction =
        """
        Summarize the conversation prefix above so work can continue seamlessly without losing essential details.
        Produce a concise, high-signal Markdown summary using these exact 8 sections:

        ## Primary Request and Intent
        ## Key Technical Concepts
        ## Files and Code
        ## Errors and Fixes
        ## Pending Jobs
        ## Current Work
        ## Next Step
        ## Critical Context

        Do not call any tools. Output only the Markdown summary text.
        """;

    public const string CheckpointPreamble =
        "The earlier conversation history was condensed into the checkpoint summary below. Continue from this state.\n\n";

    /// <summary>
    /// Replays node 0's system/message + latest header tools + shadowed region derived messages verbatim
    /// so the auxiliary call is a genuine prefix of the live conversation and reuses the provider's warm KV cache.
    /// </summary>
    public static SummarizationInput BuildInput(Dsh.Core.Session.Session session, IReadOnlyList<int> shadowedSeqs)
    {
        var header = session.LatestRequestHeader();
        var messages = new List<Message>(shadowedSeqs.Count + 1);

        var nodes = session.Surface.Nodes;
        if (nodes.Count > 0 && session.EventAt(nodes[0]) is { Type: SessionEventTypes.SystemMessage } head)
        {
            var sysMsg = session.DeriveEventMessage(head);
            if (sysMsg is not null)
                messages.Add(sysMsg);
        }

        foreach (var seq in shadowedSeqs)
        {
            var ev = session.EventAt(seq);
            if (ev is null) continue;
            var msg = session.DeriveEventMessage(ev);
            if (msg is not null)
                messages.Add(msg);
        }

        return new SummarizationInput(messages, header?.Tools);
    }

    public static IReadOnlyList<ContentBlock> FrameSummary(IReadOnlyList<ContentBlock> summaryBlocks)
    {
        var text = string.Join("\n", summaryBlocks.OfType<TextBlock>().Select(b => b.Text)).Trim();
        return [new TextBlock($"{CheckpointPreamble}<compacted-summary>\n{text}\n</compacted-summary>")];
    }

    public static async Task<SummaryResult> SummarizeWithLlmAsync(
        LlmRuntime llm,
        SummarizationInput input,
        IAgent agent,
        string? overrideProvider,
        string? overrideModel,
        int? maxTokens,
        CancellationToken ct)
    {
        var route = agent.CurrentModel()
            ?? new ModelSelection(
                agent.Options.Provider ?? throw new InvalidOperationException("No active LLM provider for compaction."),
                agent.Options.Model ?? throw new InvalidOperationException("No active LLM model for compaction."));

        var provider = overrideProvider ?? route.Provider;
        var model = overrideModel ?? route.Model;

        var requestMessages = new List<Message>(input.Messages.Count + 1);
        requestMessages.AddRange(input.Messages);
        requestMessages.Add(new UserMessage(
            Id: $"compact-req-{Guid.NewGuid():N}",
            Content: [new TextBlock(CompactionInstruction)],
            Source: new UserMessageSource("compaction-instruction")));

        var options = new GenerateOptions(
            Provider: provider,
            Model: model,
            Messages: requestMessages,
            Tools: input.Tools,
            MaxTokens: maxTokens,
            SessionId: agent.Session.Id,
            Purpose: "compaction",
            CancellationToken: ct);

        var assembler = new BlockAssembler();
        TokenUsage? usage = null;
        FinishReason? finish = null;

        await foreach (var chunk in llm.Stream(options).WithCancellation(ct).ConfigureAwait(false))
        {
            assembler.Push(chunk);
            if (chunk is UsageChunk u) usage = u.Usage;
            if (chunk is FinishChunk f) finish = f.Reason;
        }

        // Fail-closed finish validation.
        switch (finish)
        {
            case MaxTokensFinish:
                throw new LlmException(new LlmFailure("MAX_TOKENS", "Compaction summary truncated at maxTokens."));
            case ErrorFinish err:
                throw new LlmException(err.Failure);
            case AbortedFinish ab:
                throw new OperationCanceledException(ab.Failure.Message, ct);
            case null:
                throw new LlmException(new LlmFailure(LlmFailureCodes.StreamClosed, "Compaction stream ended without finish."));
        }

        var rawBlocks = assembler.Blocks();
        if (rawBlocks.Any(b => b is ImageBlock))
            throw new LlmException(new LlmFailure("UNSUPPORTED_CONTENT", "Compaction summary cannot contain image blocks."));

        // Strip reasoning and tool calls; retain only text summary blocks.
        var summaryTextBlocks = rawBlocks
            .OfType<TextBlock>()
            .Where(t => !string.IsNullOrWhiteSpace(t.Text))
            .Cast<ContentBlock>()
            .ToList();

        if (summaryTextBlocks.Count == 0)
            throw new LlmException(new LlmFailure(LlmFailureCodes.EmptyResponse, "Compaction summarizer returned empty text."));

        return new SummaryResult(
            Summary: summaryTextBlocks,
            RawOutput: rawBlocks,
            Provider: provider,
            Model: model,
            MaxTokens: maxTokens,
            Usage: usage,
            LlmStreamCall: true);
    }
}
