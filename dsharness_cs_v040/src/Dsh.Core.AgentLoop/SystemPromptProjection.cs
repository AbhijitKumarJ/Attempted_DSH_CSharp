using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Core.AgentLoop;

internal sealed class SystemPromptProjection
{
    private string? _lastCommittedPrompt;
    private bool _hasNodeZero;

    public SystemPromptProjection(Session.Session session)
    {
        var nodes = session.Surface.Nodes;
        if (nodes.Count > 0 && session.EventAt(nodes[0]) is { Type: SessionEventTypes.SystemMessage } head)
        {
            _hasNodeZero = true;
            var msg = LosslessJson.Deserialize<SystemMessageEventData>(head.Data).Message;
            _lastCommittedPrompt = string.Join("\n\n", msg.Content.OfType<TextBlock>().Select(b => b.Text));
        }
    }

    public void Reconcile(Session.Session session, string renderedPrompt, SystemPromptUpdateMode updateMode, bool startsNewSeries)
    {
        if (!_hasNodeZero)
        {
            ContentBlock[] blocks = string.IsNullOrEmpty(renderedPrompt)
                ? []
                : [new TextBlock(renderedPrompt)];

            session.Append(
                SessionEventTypes.SystemMessage,
                new SystemMessageEventData(new SystemMessage($"sys-{Guid.NewGuid():N}", blocks)),
                new SurfaceIntent(SurfaceOp.Append));

            _hasNodeZero = true;
            _lastCommittedPrompt = renderedPrompt;
            return;
        }

        if (string.Equals(_lastCommittedPrompt, renderedPrompt, StringComparison.Ordinal))
            return; // Unchanged: write nothing to preserve KV cache prefix.

        ContentBlock[] updatedBlocks = string.IsNullOrEmpty(renderedPrompt)
            ? []
            : [new TextBlock(renderedPrompt)];
        var msg = new SystemMessage($"sys-{Guid.NewGuid():N}", updatedBlocks);

        if (updateMode == SystemPromptUpdateMode.InHistory && !startsNewSeries && updatedBlocks.Length > 0)
        {
            session.Append(
                SessionEventTypes.SystemMessage,
                new SystemMessageEventData(msg),
                new SurfaceIntent(SurfaceOp.Append));
        }
        else
        {
            var headSeq = session.Surface.Nodes[0];
            session.Append(
                SessionEventTypes.SystemMessage,
                new SystemMessageEventData(msg),
                new SurfaceIntent(SurfaceOp.Replace(headSeq, headSeq), SourceEventSeqs: [headSeq]));
        }

        _lastCommittedPrompt = renderedPrompt;
    }
}
