using System.Globalization;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Cordis.Net.Loader;

public static class YamlPatchParser
{
    private static readonly HashSet<string> ExpressionTags = new(StringComparer.Ordinal)
    {
        "!env", "!path", "!platform", "!cwd", "!ctx", "!expr", "!!js", "tag:yaml.org,2002:js"
    };

    public static IReadOnlyList<PatchOp> Parse(string yamlText, string sourceLabel)
    {
        if (string.IsNullOrWhiteSpace(yamlText))
            return [];

        var stream = new YamlStream();
        using var reader = new StringReader(yamlText);
        try
        {
            stream.Load(reader);
        }
        catch (YamlException ex)
        {
            throw new FormatException($"{sourceLabel}: {ex.Message}", ex);
        }

        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is null)
            return [];

        var root = stream.Documents[0].RootNode;
        if (root is YamlScalarNode scalar && string.IsNullOrWhiteSpace(scalar.Value))
            return [];

        if (root is not YamlSequenceNode seq)
            throw new FormatException($"{sourceLabel}: patch file root must be a YAML sequence.");

        var ops = new List<PatchOp>(seq.Children.Count);
        for (var i = 0; i < seq.Children.Count; i++)
        {
            if (seq.Children[i] is not YamlMappingNode map)
                throw new FormatException($"{sourceLabel}[{i}]: patch operation must be a mapping.");

            ops.Add(ParsePatchOp(map, sourceLabel, i));
        }

        return ops;
    }

    private static PatchOp ParsePatchOp(YamlMappingNode map, string sourceLabel, int index)
    {
        if (TryGetKey(map, "insert", out var insertNode))
        {
            if (insertNode is not YamlSequenceNode insertSeq)
                throw new FormatException($"{sourceLabel}[{index}].insert must be a sequence.");

            var rows = new List<PluginRow>(insertSeq.Children.Count);
            for (var r = 0; r < insertSeq.Children.Count; r++)
            {
                if (insertSeq.Children[r] is not YamlMappingNode rowMap)
                    throw new FormatException($"{sourceLabel}[{index}].insert[{r}] must be a mapping.");
                rows.Add(ParseRow(rowMap, sourceLabel, $"{index}.insert[{r}]"));
            }
            return new PatchOp { Insert = rows };
        }

        var targetId = TryGetLiteralString(map, "id", sourceLabel, index);
        var hasName = TryGetKey(map, "name", out var nameNode);
        var hasInject = TryGetKey(map, "inject", out var injectNode);
        var hasDisabled = TryGetKey(map, "disabled", out var disabledNode);
        var hasConfig = TryGetKey(map, "config", out var configNode);

        return new PatchOp
        {
            TargetId = targetId,
            HasName = hasName,
            Name = hasName ? RequireLiteralString(nameNode!, $"{sourceLabel}[{index}].name") : null,
            HasInject = hasInject,
            Inject = hasInject ? ParseStringList(injectNode!, $"{sourceLabel}[{index}].inject") : null,
            HasDisabled = hasDisabled,
            Disabled = hasDisabled ? ParseDisabled(disabledNode!, $"{sourceLabel}[{index}].disabled") : null,
            HasConfig = hasConfig,
            Config = hasConfig ? ParseValue(configNode!) : null
        };
    }

    private static PluginRow ParseRow(YamlMappingNode map, string sourceLabel, string path)
    {
        var id = TryGetLiteralString(map, "id", sourceLabel, path);
        if (!TryGetKey(map, "name", out var nameNode))
            throw new FormatException($"{sourceLabel}[{path}]: inserted row requires a literal 'name'.");

        var name = RequireLiteralString(nameNode!, $"{sourceLabel}[{path}].name");
        var inject = TryGetKey(map, "inject", out var injectNode)
            ? ParseStringList(injectNode!, $"{sourceLabel}[{path}].inject")
            : [];
        var disabled = TryGetKey(map, "disabled", out var disabledNode)
            ? ParseDisabled(disabledNode!, $"{sourceLabel}[{path}].disabled")
            : null;
        var config = TryGetKey(map, "config", out var configNode)
            ? ParseValue(configNode!)
            : null;

        return new PluginRow
        {
            Id = id,
            Name = name,
            Inject = inject,
            Disabled = disabled,
            Config = config,
            SourceLayer = sourceLabel
        };
    }

    private static ConfigValue ParseDisabled(YamlNode node, string path)
    {
        var value = ParseValue(node);
        return value switch
        {
            ConfigBool or ConfigNull or ConfigExpression => value,
            _ => throw new FormatException($"{path}: 'disabled' accepts only boolean, null, or an expression tag.")
        };
    }

    private static ConfigValue ParseValue(YamlNode node)
    {
        if (node is YamlScalarNode scalar)
        {
            var tag = GetTagValue(scalar);
            if (!string.IsNullOrEmpty(tag) && ExpressionTags.Contains(tag))
            {
                var normalizedTag = tag == "tag:yaml.org,2002:js" ? "!!js" : tag;
                return new ConfigExpression(normalizedTag, scalar.Value ?? string.Empty);
            }

            if (scalar.Style is YamlDotNet.Core.ScalarStyle.SingleQuoted
                or YamlDotNet.Core.ScalarStyle.DoubleQuoted
                or YamlDotNet.Core.ScalarStyle.Literal
                or YamlDotNet.Core.ScalarStyle.Folded)
            {
                return new ConfigString(scalar.Value ?? string.Empty);
            }

            var raw = scalar.Value;
            if (raw is null || raw is "" or "null" or "~") return ConfigNull.Instance;
            if (bool.TryParse(raw, out var b)) return new ConfigBool(b);
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n))
                return new ConfigNumber(n);

            return new ConfigString(raw);
        }

        if (node is YamlSequenceNode seq)
            return new ConfigList([.. seq.Children.Select(ParseValue)]);

        if (node is YamlMappingNode map)
        {
            var dict = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
            foreach (var (k, v) in map.Children)
            {
                var key = (k as YamlScalarNode)?.Value ?? throw new FormatException("YAML map key must be a scalar.");
                dict[key] = ParseValue(v);
            }
            return new ConfigMap(dict);
        }

        return ConfigNull.Instance;
    }

    private static bool TryGetKey(YamlMappingNode map, string key, out YamlNode? value)
    {
        foreach (var (k, v) in map.Children)
        {
            if (k is YamlScalarNode s && s.Value == key)
            {
                value = v;
                return true;
            }
        }
        value = null;
        return false;
    }

    private static string? TryGetLiteralString(YamlMappingNode map, string key, string sourceLabel, object path) =>
        TryGetKey(map, key, out var node) ? RequireLiteralString(node!, $"{sourceLabel}[{path}].{key}") : null;

    private static string RequireLiteralString(YamlNode node, string path)
    {
        if (node is not YamlScalarNode s || (GetTagValue(s) is { } tag && ExpressionTags.Contains(tag)))
            throw new FormatException($"{path}: must be a literal string (expressions are only allowed in 'config' and 'disabled').");
        return s.Value ?? string.Empty;
    }

    private static string? GetTagValue(YamlScalarNode scalar) =>
        scalar.Tag.IsEmpty || scalar.Tag.IsNonSpecific ? null : scalar.Tag.Value;

    private static IReadOnlyList<string> ParseStringList(YamlNode node, string path)
    {
        if (node is not YamlSequenceNode seq)
            throw new FormatException($"{path}: must be a sequence of literal strings.");
        return [.. seq.Children.Select((c, i) => RequireLiteralString(c, $"{path}[{i}]"))];
    }
}
