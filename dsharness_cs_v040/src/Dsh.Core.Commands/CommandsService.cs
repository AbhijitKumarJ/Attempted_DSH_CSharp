using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Cordis.Net;
using Dsh.Core.Agent;
using Dsh.Core.Scope;
using Dsh.Core.Session;
using Dsh.Llm.Core;
using Dsh.Sdk.Protocol;

namespace Dsh.Core.Commands;

public static class CommandEventTypes
{
    public const string Run = "command/run";
    public const string Done = "command/done";
}

public static class CommandKeys
{
    public static readonly ServiceKey<CommandsService> Commands = new("commands");
}

public sealed record CommandRunEventData(string CommandId, string Name, string Args);
public sealed record CommandDoneEventData(string CommandId, string Kind, string? Text = null);

public sealed record CommandDescriptor(
    string Name,
    string BuiltinId,
    string Description,
    IReadOnlyList<string>? Aliases = null);

public sealed record CommandInvocation(
    IAgent Agent,
    string RawArgs,
    IReadOnlyList<ContentBlock> Attachments,
    CancellationToken CancellationToken);

public sealed record CommandOutcome(
    bool Success,
    string Text,
    bool StartedModelActivity = false);

public delegate ValueTask<CommandOutcome> CommandHandler(CommandInvocation invocation);

public sealed record CommandDefinition(
    CommandDescriptor Descriptor,
    CommandHandler Handler);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.Strict)]
[JsonSerializable(typeof(CommandRunEventData))]
[JsonSerializable(typeof(CommandDoneEventData))]
public sealed partial class CommandsJsonContext : JsonSerializerContext
{
#pragma warning disable CA2255
    [ModuleInitializer]
    internal static void Register() => LosslessJson.RegisterResolver(Default);
#pragma warning restore CA2255
}

public sealed class CommandsPlugin : IPlugin
{
    public string Name => "@dsh/commands";

    public ValueTask ApplyAsync(HarnessContext ctx, object? config)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ctx.Provide(CommandKeys.Commands, new CommandsService(ctx));
        return ValueTask.CompletedTask;
    }
}

public sealed class CommandsService(HarnessContext defContext) : HarnessService(defContext)
{
    private sealed class CommandLayer : IScopeLayer
    {
        public NamedEntries<CommandDefinition> Commands { get; } = new();
        public bool IsEmpty => Commands.IsEmpty;
    }

    private readonly ScopedLayers<CommandLayer> _layers = new(() => new CommandLayer());

    public EffectHandle Register(CommandDefinition definition)
    {
        var scopeKey = ScopeRuntime.ScopeOf(UseContext);
        var layer = _layers.GetOrCreateFor(UseContext);
        return layer.Commands.Set(UseContext, definition.Descriptor.Name, definition, () => _layers.PruneIfEmpty(scopeKey));
    }

    private static object ScopeKeyOf(IAgent agent) =>
        ScopeRuntime.ScopeOf(agent.Context) ?? agent.Id;

    public IReadOnlyList<CommandDescriptor> List(IAgent agent) =>
        ResolveMap(ScopeKeyOf(agent)).Values.Select(d => d.Descriptor).ToList();

    public CommandDefinition? Resolve(IAgent agent, string nameOrAlias)
    {
        var map = ResolveMap(ScopeKeyOf(agent));
        if (map.TryGetValue(nameOrAlias, out var exact)) return exact;

        foreach (var def in map.Values)
        {
            if (def.Descriptor.Aliases is { Count: > 0 } aliases
                && aliases.Any(a => string.Equals(a, nameOrAlias, StringComparison.OrdinalIgnoreCase)))
                return def;
        }
        return null;
    }

    /// <summary>
    /// Recognizes supported SDK slash commands by BuiltinId; returns null for unrecognized text.
    /// </summary>
    public (CommandDefinition Definition, string RawArgs)? TryParseSdkCommand(IAgent agent, string text)
    {
        var trimmed = text.Trim();
        if (!trimmed.StartsWith('/')) return null;

        var wsIdx = trimmed.IndexOfAny([' ', '\t', '\r', '\n']);
        var cmdName = wsIdx < 0 ? trimmed[1..] : trimmed[1..wsIdx];
        var rawArgs = wsIdx < 0 ? string.Empty : trimmed[(wsIdx + 1)..].Trim();

        var def = Resolve(agent, cmdName);
        if (def is null) return null;

        return def.Descriptor.BuiltinId switch
        {
            "compact" when wsIdx < 0 => (def, string.Empty),
            "permission" when rawArgs.Length > 0 => (def, rawArgs),
            "plan" or "goal" => (def, rawArgs),
            _ => null
        };
    }

    public async ValueTask<(CommandExecution Execution, bool StartedModelActivity)> ExecuteAsync(
        IAgent agent,
        CommandDefinition definition,
        string rawArgs,
        IReadOnlyList<ContentBlock>? attachments = null,
        CancellationToken cancellationToken = default)
    {
        var commandId = $"cmd_{Guid.NewGuid():N}";
        agent.Session.Append(CommandEventTypes.Run, new CommandRunEventData(commandId, definition.Descriptor.Name, rawArgs));

        CommandOutcome outcome;
        try
        {
            outcome = await definition.Handler(new CommandInvocation(
                Agent: agent,
                RawArgs: rawArgs,
                Attachments: attachments ?? [],
                CancellationToken: cancellationToken)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            outcome = new CommandOutcome(Success: false, Text: ex.Message, StartedModelActivity: false);
        }

        var kind = outcome.Success ? "success" : "error";
        agent.Session.Append(CommandEventTypes.Done, new CommandDoneEventData(commandId, kind, outcome.Text));

        var exec = new CommandExecution(commandId, definition.Descriptor.Name, new CommandResultPayload(kind, outcome.Text));
        return (exec, outcome.StartedModelActivity);
    }

    private Dictionary<string, CommandDefinition> ResolveMap(object? scopeKey)
    {
        var map = new Dictionary<string, CommandDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var layer in _layers.LayersFor(scopeKey))
        {
            foreach (var (name, def) in layer.Commands.Snapshot())
                map[name] = def;
        }
        return map;
    }
}
