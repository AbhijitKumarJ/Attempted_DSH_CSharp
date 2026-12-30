namespace Cordis.Net.Loader;

public abstract record ConfigValue;

public sealed record ConfigNull : ConfigValue
{
    public static readonly ConfigNull Instance = new();
}

public sealed record ConfigBool(bool Value) : ConfigValue;
public sealed record ConfigNumber(double Value) : ConfigValue;
public sealed record ConfigString(string Value) : ConfigValue;
public sealed record ConfigList(IReadOnlyList<ConfigValue> Items) : ConfigValue;
public sealed record ConfigMap(IReadOnlyDictionary<string, ConfigValue> Entries) : ConfigValue;

/// <summary>
/// Inert expression marker (mirrors Cordis's `{ "__jsExpr": "..." }`).
/// Supports !env, !path, !platform, !cwd, !ctx, !expr, and !!js tags.
/// </summary>
public sealed record ConfigExpression(string Tag, string Expression) : ConfigValue;

public sealed record PluginRow
{
    public string? Id { get; init; }
    public required string Name { get; init; }
    public IReadOnlyList<string> Inject { get; init; } = [];
    public ConfigValue? Disabled { get; init; }
    public ConfigValue? Config { get; init; }
    public string? SourceLayer { get; init; }
    public List<string> PatchedBy { get; init; } = [];
}

public sealed record PatchOp
{
    public IReadOnlyList<PluginRow>? Insert { get; init; }
    public string? TargetId { get; init; }
    public bool HasName { get; init; }
    public string? Name { get; init; }
    public bool HasInject { get; init; }
    public IReadOnlyList<string>? Inject { get; init; }
    public bool HasDisabled { get; init; }
    public ConfigValue? Disabled { get; init; }
    public bool HasConfig { get; init; }
    public ConfigValue? Config { get; init; }
}

public sealed record PatchLayer(string Label, IReadOnlyList<PatchOp> Operations);

public sealed record ComposedTree(
    IReadOnlyList<PluginRow> Rows,
    IReadOnlyList<string> Warnings);
