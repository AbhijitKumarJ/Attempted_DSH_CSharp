using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Goal;

public sealed record DurableGoalState(
    GoalSnapshot Goal,
    int RoundsStarted,
    long CreatedAt,
    long UpdatedAt);

/// <summary>Strict event-sourced fold: reconstructs durable goal state from committed events only.</summary>
public static class GoalProjection
{
    public static DurableGoalState? Fold(Session session)
    {
        DurableGoalState? current = null;

        foreach (var ev in session.SnapshotEvents())
        {
            if (ev.Type == GoalEventTypes.Change)
                current = ApplyChange(current, ev);
            else if (ev.Type == SessionEventTypes.UserMessage)
                current = ApplyUserMessageIfGoalRound(current, ev);
        }

        return current;
    }

    private static DurableGoalState? ApplyChange(DurableGoalState? current, SessionEvent ev)
    {
        var data = ev.Data;
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("operation", out var opProp)
            || opProp.ValueKind != JsonValueKind.String)
        {
            throw new GoalException($"Malformed goal/change event at seq {ev.Seq}.", GoalErrorCodes.CorruptHistory);
        }

        var op = opProp.GetString()!;
        if (op is not (GoalOperations.Create or GoalOperations.Edit or GoalOperations.Pause
            or GoalOperations.Resume or GoalOperations.Complete or GoalOperations.Block or GoalOperations.Clear))
        {
            throw new GoalException($"Unknown goal change operation '{op}' at seq {ev.Seq}.", GoalErrorCodes.CorruptHistory);
        }

        if (op == GoalOperations.Clear)
        {
            GoalClearChangeMeta clear;
            try { clear = LosslessJson.Deserialize<GoalClearChangeMeta>(data); }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new GoalException($"Malformed goal clear tombstone at seq {ev.Seq}.", GoalErrorCodes.CorruptHistory, ex);
            }

            if (clear.Cleared is null)
                throw new GoalException($"Goal clear tombstone at seq {ev.Seq} has no cleared ref.", GoalErrorCodes.CorruptHistory);

            if (current is null
                || current.Goal.Id != clear.Cleared.Id
                || clear.Cleared.Revision != current.Goal.Revision + 1)
            {
                throw new GoalException(
                    $"Invalid goal clear tombstone at seq {ev.Seq}.",
                    GoalErrorCodes.CorruptHistory);
            }
            return null;
        }

        GoalSnapshotChangeMeta change;
        try { change = LosslessJson.Deserialize<GoalSnapshotChangeMeta>(data); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new GoalException($"Malformed goal snapshot at seq {ev.Seq}.", GoalErrorCodes.CorruptHistory, ex);
        }

        var next = change.Goal
            ?? throw new GoalException($"Goal snapshot at seq {ev.Seq} is missing.", GoalErrorCodes.CorruptHistory);

        if (op == GoalOperations.Create)
        {
            if (current is not null && current.Goal.Phase != GoalPhases.Complete)
            {
                throw new GoalException(
                    $"goal/change create at seq {ev.Seq} attempted to overwrite non-complete goal '{current.Goal.Id}'.",
                    GoalErrorCodes.CorruptHistory);
            }

            if (next.Revision != 1 || next.Phase != GoalPhases.Active || change.RoundsStarted != 0)
            {
                throw new GoalException(
                    $"Invalid initial goal snapshot at seq {ev.Seq}.",
                    GoalErrorCodes.CorruptHistory);
            }

            return new DurableGoalState(next, change.RoundsStarted, change.CreatedAt, change.UpdatedAt);
        }

        if (current is null
            || current.Goal.Id != next.Id
            || next.Revision != current.Goal.Revision + 1)
        {
            throw new GoalException(
                $"Non-contiguous goal revision at seq {ev.Seq} for operation '{op}'.",
                GoalErrorCodes.CorruptHistory);
        }

        if (next.Phase == GoalPhases.Blocked && next.BlockedReason is null)
            throw new GoalException($"Blocked goal at seq {ev.Seq} is missing blockedReason.", GoalErrorCodes.CorruptHistory);
        if (next.Phase != GoalPhases.Blocked && next.BlockedReason is not null)
            throw new GoalException($"Non-blocked goal at seq {ev.Seq} carries blockedReason.", GoalErrorCodes.CorruptHistory);

        if (change.RoundsStarted != current.RoundsStarted)
        {
            throw new GoalException(
                $"goal/change at seq {ev.Seq} illegally mutated roundsStarted ({current.RoundsStarted} -> {change.RoundsStarted}).",
                GoalErrorCodes.CorruptHistory);
        }

        return new DurableGoalState(next, current.RoundsStarted, current.CreatedAt, change.UpdatedAt);
    }

    private static DurableGoalState? ApplyUserMessageIfGoalRound(DurableGoalState? current, SessionEvent ev)
    {
        if (!TryExtractGoalRoundAttribution(ev.Data, out var attr))
            return current;

        // A goal-round message is enqueued before the real agent commits it into the session.
        // A terminal/clear/edit can land in that window, so a late arrival must be ignored
        // rather than poisoning the fold forever. Genuine forward gaps on an active goal
        // with a matching revision remain corrupt history.
        if (current is null
            || current.Goal.Id != attr.GoalId
            || current.Goal.Phase != GoalPhases.Active
            || attr.Revision != current.Goal.Revision
            || attr.Round <= current.RoundsStarted)
        {
            return current;
        }

        if (attr.Round != current.RoundsStarted + 1)
            throw new GoalException($"Goal round message at seq {ev.Seq} has non-sequential round {attr.Round} (expected {current.RoundsStarted + 1}).", GoalErrorCodes.CorruptHistory);

        if (attr.Round > current.Goal.MaxGoalRounds)
            throw new GoalException($"Goal round message at seq {ev.Seq} exceeds maxGoalRounds ({current.Goal.MaxGoalRounds}).", GoalErrorCodes.CorruptHistory);

        return current with { RoundsStarted = attr.Round };
    }

    public static bool TryExtractGoalRoundAttribution(JsonElement userMessageEventData, out GoalRoundAttribution attribution)
    {
        attribution = default!;
        if (userMessageEventData.ValueKind != JsonValueKind.Object) return false;

        var msgObj = userMessageEventData.TryGetProperty("message", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : userMessageEventData;

        if (!msgObj.TryGetProperty("source", out var src) || src.ValueKind != JsonValueKind.Object)
            return false;

        if (!src.TryGetProperty("kind", out var kindProp)
            || kindProp.ValueKind != JsonValueKind.String
            || !string.Equals(kindProp.GetString(), GoalEventTypes.RoundMessageSourceKind, StringComparison.Ordinal))
        {
            return false;
        }

        if (TryReadAttributionFields(src, out attribution))
            return true;

        if (src.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object
            && TryReadAttributionFields(meta, out attribution))
        {
            return true;
        }

        if (msgObj.TryGetProperty("id", out var idProp) && idProp.ValueKind == JsonValueKind.String)
        {
            var id = idProp.GetString()!;
            if (TryParseGoalRoundMessageId(id, out attribution))
                return true;
        }

        return false;
    }

    public static string FormatGoalRoundMessageId(string goalId, int revision, int round) =>
        $"goal-round:{goalId}:{revision}:{round}:{Guid.NewGuid():N}";

    public static bool TryParseGoalRoundMessageId(string messageId, out GoalRoundAttribution attribution)
    {
        attribution = default!;
        if (!messageId.StartsWith("goal-round:", StringComparison.Ordinal)) return false;
        var parts = messageId.Split(':');
        if (parts.Length < 4) return false;
        if (!int.TryParse(parts[2], out var rev) || !int.TryParse(parts[3], out var round) || round <= 0)
            return false;
        attribution = new GoalRoundAttribution(parts[1], rev, round);
        return true;
    }

    private static bool TryReadAttributionFields(JsonElement obj, out GoalRoundAttribution attribution)
    {
        attribution = default!;
        if (obj.TryGetProperty("goalId", out var g) && g.ValueKind == JsonValueKind.String
            && obj.TryGetProperty("revision", out var r) && r.TryGetInt32(out var rev)
            && obj.TryGetProperty("round", out var rn) && rn.TryGetInt32(out var round) && round > 0)
        {
            attribution = new GoalRoundAttribution(g.GetString()!, rev, round);
            return true;
        }
        return false;
    }
}
