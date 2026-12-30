using System.Text.Json;
using Dsh.Core.Session;

namespace Dsh.Interaction.ActionCards;

/// <summary>
/// Pure fold recovering action-card proposals and decisions from committed session events.
/// Ported from <c>@deepseek-ai/dsh-action-cards/projection</c>.
/// </summary>
public static class ActionCardProjection
{
    public static ActionCardState CreateInitial(int inheritedEventCount = 0, bool offers = true) =>
        new(
            InheritedEventCount: inheritedEventCount,
            Offers: offers,
            View: new ActionCardView(
                new Dictionary<string, ActionCardProposal>(StringComparer.Ordinal),
                new Dictionary<string, ActionCardDecision>(StringComparer.Ordinal)),
            AdmittedTurn: null,
            PendingStatus: new Dictionary<string, int>(StringComparer.Ordinal));

    public static ActionCardState Apply(ActionCardState state, SessionEvent ev)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(ev);

        if (ev.Seq < state.InheritedEventCount)
            return state;

        if (string.Equals(ev.Type, ActionCardEventTypes.Decision, StringComparison.Ordinal))
        {
            var decision = TryParseDecision(ev.Data);
            if (decision is null)
                return state;

            var decisions = new Dictionary<string, ActionCardDecision>(state.View.Decisions, StringComparer.Ordinal)
            {
                [decision.CardId] = decision
            };
            var pending = new Dictionary<string, int>(state.PendingStatus, StringComparer.Ordinal)
            {
                [decision.CardId] = ev.Seq
            };
            return state with
            {
                View = state.View with { Decisions = decisions },
                PendingStatus = pending
            };
        }

        if (!state.Offers || !string.Equals(ev.Type, SessionEventTypes.AssistantMessage, StringComparison.Ordinal))
            return state;

        if (ev.Data.ValueKind != JsonValueKind.Object)
            return state;

        if (!ev.Data.TryGetProperty("turn", out var turnEl) || !turnEl.TryGetInt32(out var turn) || turn < 0)
            return state;
        if (state.AdmittedTurn == turn)
            return state;

        if (!ev.Data.TryGetProperty("message", out var msgEl) || msgEl.ValueKind != JsonValueKind.Object)
            return state;
        if (!msgEl.TryGetProperty("id", out var idEl) || idEl.ValueKind != JsonValueKind.String)
            return state;
        var cardId = idEl.GetString();
        if (string.IsNullOrWhiteSpace(cardId))
            return state;

        if (!msgEl.TryGetProperty("content", out var contentEl) || contentEl.ValueKind != JsonValueKind.Array)
            return state;

        foreach (var block in contentEl.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object)
                continue;
            if (!block.TryGetProperty("type", out var typeEl) || typeEl.GetString() != "text")
                continue;
            if (!block.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String)
                continue;

            foreach (var fence in ActionCardFenceParser.ExtractFences(textEl.GetString() ?? string.Empty))
            {
                var proposal = TryParseProposal(cardId, turn, fence);
                if (proposal is null)
                    continue;

                var proposals = new Dictionary<string, ActionCardProposal>(state.View.Proposals, StringComparer.Ordinal)
                {
                    [cardId] = proposal
                };
                return state with
                {
                    View = state.View with { Proposals = proposals },
                    AdmittedTurn = turn
                };
            }
        }

        return state;
    }

    private static ActionCardProposal? TryParseProposal(string cardId, int turn, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            if (!TryGetNonEmptyString(root, "action", out var action)) return null;
            if (!TryGetNonEmptyString(root, "title", out var title)) return null;
            if (!TryGetNonEmptyString(root, "brief", out var brief)) return null;
            if (!root.TryGetProperty("details", out var details) || details.ValueKind != JsonValueKind.Object) return null;

            return new ActionCardProposal(cardId, turn, action, title.Trim(), brief.Trim(), details.Clone());
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ActionCardDecision? TryParseDecision(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        if (!TryGetNonEmptyString(root, "cardId", out var cardId)) return null;
        if (!TryGetNonEmptyString(root, "action", out var action)) return null;
        if (!TryGetNonEmptyString(root, "phase", out var phase)) return null;
        JsonElement? data = root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object
            ? dataEl.Clone()
            : null;
        return new ActionCardDecision(cardId, action, phase, data);
    }

    private static bool TryGetNonEmptyString(JsonElement obj, string prop, out string value)
    {
        value = string.Empty;
        if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String)
            return false;
        var s = el.GetString();
        if (string.IsNullOrWhiteSpace(s))
            return false;
        value = s;
        return true;
    }
}
