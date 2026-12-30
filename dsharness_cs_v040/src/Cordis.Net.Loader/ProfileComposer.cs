using System.Globalization;
using System.Text;

namespace Cordis.Net.Loader;

public static class ProfileComposer
{
    public static ComposedTree Compose(IEnumerable<PatchLayer> layers)
    {
        var rows = new List<PluginRow>();
        var warnings = new List<string>();

        foreach (var layer in layers)
        {
            foreach (var op in layer.Operations)
            {
                if (op.Insert is not null)
                {
                    foreach (var row in op.Insert)
                    {
                        rows.Add(row with
                        {
                            SourceLayer = layer.Label,
                            PatchedBy = []
                        });
                    }
                    continue;
                }

                if (string.IsNullOrWhiteSpace(op.TargetId))
                {
                    warnings.Add($"{layer.Label}: ignoring non-insert patch entry without a non-empty 'id'.");
                    continue;
                }

                var idx = rows.FindIndex(r => string.Equals(r.Id, op.TargetId, StringComparison.Ordinal));
                if (idx < 0)
                {
                    warnings.Add($"{layer.Label}: patch target id '{op.TargetId}' did not match any existing row.");
                    continue;
                }

                var target = rows[idx];
                var patchedBy = new List<string>(target.PatchedBy);
                if (!patchedBy.Contains(layer.Label))
                    patchedBy.Add(layer.Label);

                // Whole-config replacement: a patch replaces the targeted row's complete config value (never deep-merges).
                rows[idx] = target with
                {
                    Name = op.HasName ? op.Name! : target.Name,
                    Inject = op.HasInject ? op.Inject! : target.Inject,
                    Disabled = op.HasDisabled ? op.Disabled : target.Disabled,
                    Config = op.HasConfig ? op.Config : target.Config,
                    PatchedBy = patchedBy
                };
            }
        }

        return new ComposedTree(rows, warnings);
    }

    public static string RenderDump(ComposedTree tree, string profileName, bool defaultOnly)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Composed Cordis tree for profile '{profileName}' ({(defaultOnly ? "default bundles only" : "all layers")})");
        sb.AppendLine("# Expressions remain unevaluated.");

        if (tree.Rows.Count == 0)
        {
            sb.AppendLine("[]");
            return sb.ToString();
        }

        foreach (var row in tree.Rows)
        {
            sb.AppendLine();
            sb.AppendLine($"# source: {row.SourceLayer}");
            foreach (var patcher in row.PatchedBy)
                sb.AppendLine($"# patched by: {patcher}");

            var prefix = "- ";
            if (!string.IsNullOrEmpty(row.Id))
            {
                sb.AppendLine($"{prefix}id: {FormatScalar(row.Id)}");
                prefix = "  ";
            }

            sb.AppendLine($"{prefix}name: {FormatScalar(row.Name)}");

            if (row.Inject.Count > 0)
                sb.AppendLine($"  inject: [{string.Join(", ", row.Inject.Select(FormatScalar))}]");

            if (row.Disabled is not null)
                sb.AppendLine($"  disabled: {FormatInline(row.Disabled)}");

            if (row.Config is not null)
            {
                if (row.Config is ConfigMap { Entries.Count: > 0 })
                {
                    sb.AppendLine("  config:");
                    WriteValue(sb, row.Config, indent: 4);
                }
                else if (row.Config is ConfigList { Items.Count: > 0 })
                {
                    sb.AppendLine("  config:");
                    WriteValue(sb, row.Config, indent: 4);
                }
                else
                {
                    sb.AppendLine($"  config: {FormatInline(row.Config)}");
                }
            }
        }

        return sb.ToString();
    }

    private static void WriteValue(StringBuilder sb, ConfigValue value, int indent)
    {
        var pad = new string(' ', indent);
        switch (value)
        {
            case ConfigMap map:
                foreach (var (k, v) in map.Entries)
                {
                    if (v is ConfigMap { Entries.Count: > 0 } or ConfigList { Items.Count: > 0 })
                    {
                        sb.AppendLine($"{pad}{k}:");
                        WriteValue(sb, v, indent + 2);
                    }
                    else
                    {
                        sb.AppendLine($"{pad}{k}: {FormatInline(v)}");
                    }
                }
                break;

            case ConfigList list:
                foreach (var item in list.Items)
                {
                    if (item is ConfigMap { Entries.Count: > 0 } or ConfigList { Items.Count: > 0 })
                    {
                        sb.AppendLine($"{pad}-");
                        WriteValue(sb, item, indent + 2);
                    }
                    else
                    {
                        sb.AppendLine($"{pad}- {FormatInline(item)}");
                    }
                }
                break;

            default:
                sb.AppendLine($"{pad}{FormatInline(value)}");
                break;
        }
    }

    private static string FormatInline(ConfigValue value) => value switch
    {
        ConfigNull => "null",
        ConfigBool b => b.Value ? "true" : "false",
        ConfigNumber n => n.Value.ToString(CultureInfo.InvariantCulture),
        ConfigString s => FormatScalar(s.Value),
        ConfigExpression e => string.IsNullOrEmpty(e.Expression)
            ? e.Tag
            : $"{e.Tag} {(e.Expression.StartsWith('!') ? FormatScalar(e.Expression) : e.Expression)}",
        ConfigList { Items.Count: 0 } => "[]",
        ConfigMap { Entries.Count: 0 } => "{}",
        _ => FormatScalar(value.ToString() ?? string.Empty)
    };

    private static string FormatScalar(string value)
    {
        if (value.Length == 0
            || value[0] is '!' or '&' or '*' or '@' or '`' or '%' or '-' or '?' or ',' or '|' or '>'
            || value.Any(c => c is ':' or '#' or '\'' or '"' or '\n' or '[' or ']' or '{' or '}' or ' '))
            return $"'{value.Replace("'", "''")}'";
        return value;
    }
}
