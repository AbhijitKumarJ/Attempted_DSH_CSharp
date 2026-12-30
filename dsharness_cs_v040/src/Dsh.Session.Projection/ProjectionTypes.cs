using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Session;

namespace Dsh.Session.Projection;

public interface IProjectionWire<in TState>
{
    bool IncludeInSummary => true;
    object? View(TState state);
}

public interface IProjectionDefinition
{
    string Key { get; }
    int StateVersion { get; }
    bool IsClientVisible { get; }
    bool IncludeInSummary { get; }

    object InitBoxed(SessionHeader header, int inheritedEventCount);
    object ApplyBoxed(object state, SessionEvent ev);
    object? DeserializeState(JsonElement element);
    object? ViewBoxed(object state);
}

public interface IProjectionDefinition<TState> : IProjectionDefinition where TState : class
{
    IProjectionWire<TState>? Wire => null;

    TState Init(SessionHeader header, int inheritedEventCount);
    TState Apply(TState state, SessionEvent ev);

    bool IProjectionDefinition.IsClientVisible => Wire is not null;
    bool IProjectionDefinition.IncludeInSummary => Wire is { IncludeInSummary: true };

    object IProjectionDefinition.InitBoxed(SessionHeader header, int inheritedEventCount) =>
        Init(header, inheritedEventCount);

    object IProjectionDefinition.ApplyBoxed(object state, SessionEvent ev) =>
        Apply((TState)state, ev);

    object? IProjectionDefinition.DeserializeState(JsonElement element) =>
        element.ValueKind == JsonValueKind.Null ? null : LosslessJson.Deserialize<TState>(element);

    object? IProjectionDefinition.ViewBoxed(object state) =>
        Wire is null ? null : Wire.View((TState)state);
}

public interface IProjectionHandle<out TState> : IAsyncDisposable where TState : class
{
    string Key { get; }
    TState StateOf(Dsh.Core.Session.Session session);
    Func<TState> ReaderFor(Dsh.Core.Session.Session session);
}

public sealed record ProjectionSnapshot(
    int AsOfSeq,
    IReadOnlyDictionary<string, object?> Values);

public sealed record ProjectionCheckpointRow(
    int Version,
    int Seq,
    JsonElement Value);

public sealed record ProjectionCheckpoint(
    IReadOnlyDictionary<string, ProjectionCheckpointRow> Rows)
{
    public static readonly ProjectionCheckpoint Empty =
        new(new Dictionary<string, ProjectionCheckpointRow>(StringComparer.Ordinal));
}

public sealed record RestoreResult(
    ProjectionSnapshot Snapshot,
    ProjectionCheckpoint Checkpoint);

public delegate void ProjectionChangeListener(Dsh.Core.Session.Session session, string key, object? value, int asOfSeq);
public delegate void ProjectionEventChangeListener(Dsh.Core.Session.Session session, IReadOnlyDictionary<string, object?> changedViews, int asOfSeq);

public static class ProjectionKeys
{
    public static readonly ServiceKey<SessionProjectionRegistry> Projections = new("sessionProjections");
}
