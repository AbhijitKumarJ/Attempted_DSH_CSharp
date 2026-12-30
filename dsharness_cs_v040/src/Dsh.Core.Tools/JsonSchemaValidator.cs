using System.Text.Json;
using Dsh.Llm.Core;

namespace Dsh.Core.Tools;

public static class JsonSchemaErrorCodes
{
    public const string InvalidSchema = "INVALID_JSON_SCHEMA";
}

public sealed class JsonSchemaException(IReadOnlyList<string> violations)
    : HarnessException($"Invalid JSON Schema: {string.Join("; ", violations)}", JsonSchemaErrorCodes.InvalidSchema)
{
    public IReadOnlyList<string> Violations { get; } = violations;
}

/// <summary>NativeAOT-clean validator for the enforced raw JSON Schema subset.</summary>
public static class JsonSchemaValidator
{
    private static readonly HashSet<string> SupportedKeywords = new(StringComparer.Ordinal)
    {
        "type", "properties", "required", "additionalProperties", "items",
        "enum", "const", "oneOf",
        "description", "title", "default",
        "minLength", "maxLength", "minimum", "maximum", "minItems", "maxItems"
    };

    private static readonly HashSet<string> SupportedTypes = new(StringComparer.Ordinal)
    {
        "string", "number", "integer", "boolean", "null", "array", "object"
    };

    public static void AssertSupportedJsonSchema(JsonElement schema)
    {
        var violations = new List<string>();
        CheckSchemaNode(schema, "schema", violations, depth: 0);
        if (violations.Count > 0) throw new JsonSchemaException(violations);
    }

    public static void AssertObjectJsonSchema(JsonElement schema)
    {
        var violations = new List<string>();
        CheckSchemaNode(schema, "schema", violations, depth: 0);

        if (violations.Count == 0
            && (schema.ValueKind != JsonValueKind.Object
                || !schema.TryGetProperty("type", out var typeProp)
                || typeProp.ValueKind != JsonValueKind.String
                || !string.Equals(typeProp.GetString(), "object", StringComparison.Ordinal)))
        {
            violations.Add("schema.type must be \"object\" (structured output is object-rooted)");
        }

        if (violations.Count > 0) throw new JsonSchemaException(violations);
    }

    public static IReadOnlyList<string> ValidateValue(JsonElement schema, JsonElement value, string path = "value")
    {
        var violations = new List<string>();
        ValidateNode(schema, value, path, violations);
        return violations;
    }

    private static void CheckSchemaNode(JsonElement node, string path, List<string> violations, int depth)
    {
        if (depth > 64)
        {
            violations.Add($"{path}: schema nesting exceeds maximum depth of 64");
            return;
        }

        if (node.ValueKind != JsonValueKind.Object)
        {
            violations.Add($"{path}: schema node must be a JSON object");
            return;
        }

        foreach (var prop in node.EnumerateObject())
        {
            if (!SupportedKeywords.Contains(prop.Name))
                violations.Add($"{path}.{prop.Name}: unsupported JSON Schema keyword");
        }

        string? declaredType = null;
        if (node.TryGetProperty("type", out var typeProp))
        {
            if (typeProp.ValueKind != JsonValueKind.String || !SupportedTypes.Contains(typeProp.GetString()!))
                violations.Add($"{path}.type: must be one of string, number, integer, boolean, null, array, object");
            else
                declaredType = typeProp.GetString();
        }

        if (node.TryGetProperty("oneOf", out var oneOfProp))
        {
            if (oneOfProp.ValueKind != JsonValueKind.Array || oneOfProp.GetArrayLength() < 2)
                violations.Add($"{path}.oneOf: must be an array with at least 2 branches");
            else
            {
                var idx = 0;
                foreach (var branch in oneOfProp.EnumerateArray())
                    CheckSchemaNode(branch, $"{path}.oneOf[{idx++}]", violations, depth + 1);
            }
        }

        if (node.TryGetProperty("enum", out var enumProp)
            && (enumProp.ValueKind != JsonValueKind.Array || enumProp.GetArrayLength() == 0))
            violations.Add($"{path}.enum: must be a non-empty array");

        if (node.TryGetProperty("properties", out var propsProp))
        {
            if (declaredType is not null && declaredType != "object")
                violations.Add($"{path}.properties: only valid when type is \"object\"");

            if (propsProp.ValueKind != JsonValueKind.Object)
                violations.Add($"{path}.properties: must be an object");
            else
                foreach (var p in propsProp.EnumerateObject())
                    CheckSchemaNode(p.Value, $"{path}.properties.{p.Name}", violations, depth + 1);
        }

        if (node.TryGetProperty("required", out var reqProp))
        {
            if (declaredType is not null && declaredType != "object")
                violations.Add($"{path}.required: only valid when type is \"object\"");

            if (reqProp.ValueKind != JsonValueKind.Array)
                violations.Add($"{path}.required: must be an array of property names");
            else
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in reqProp.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(item.GetString()))
                        violations.Add($"{path}.required: entries must be non-empty strings");
                    else if (!seen.Add(item.GetString()!))
                        violations.Add($"{path}.required: duplicate key \"{item.GetString()}\"");
                }
            }
        }

        if (node.TryGetProperty("additionalProperties", out var addlProp))
        {
            if (declaredType is not null && declaredType != "object")
                violations.Add($"{path}.additionalProperties: only valid when type is \"object\"");

            if (addlProp.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Object))
                violations.Add($"{path}.additionalProperties: must be a boolean or schema object");
            else if (addlProp.ValueKind == JsonValueKind.Object)
                CheckSchemaNode(addlProp, $"{path}.additionalProperties", violations, depth + 1);
        }

        if (node.TryGetProperty("items", out var itemsProp))
        {
            if (declaredType is not null && declaredType != "array")
                violations.Add($"{path}.items: only valid when type is \"array\"");
            CheckSchemaNode(itemsProp, $"{path}.items", violations, depth + 1);
        }

        CheckNonNegativeInt(node, "minLength", path, violations);
        CheckNonNegativeInt(node, "maxLength", path, violations);
        CheckNonNegativeInt(node, "minItems", path, violations);
        CheckNonNegativeInt(node, "maxItems", path, violations);
        CheckFiniteNumber(node, "minimum", path, violations);
        CheckFiniteNumber(node, "maximum", path, violations);
    }

    private static void ValidateNode(JsonElement schema, JsonElement value, string path, List<string> violations)
    {
        if (schema.ValueKind != JsonValueKind.Object) return;

        if (schema.TryGetProperty("const", out var constProp))
        {
            if (!JsonDeepEquals(constProp, value))
                violations.Add($"{path}: must equal {constProp.GetRawText()}");
            return;
        }

        if (schema.TryGetProperty("enum", out var enumProp) && enumProp.ValueKind == JsonValueKind.Array)
        {
            var matched = false;
            foreach (var candidate in enumProp.EnumerateArray())
            {
                if (JsonDeepEquals(candidate, value)) { matched = true; break; }
            }
            if (!matched)
            {
                violations.Add($"{path}: must be one of {enumProp.GetRawText()}");
                return;
            }
        }

        if (schema.TryGetProperty("oneOf", out var oneOfProp) && oneOfProp.ValueKind == JsonValueKind.Array)
        {
            var matchCount = 0;
            foreach (var branch in oneOfProp.EnumerateArray())
            {
                var branchErrors = new List<string>();
                ValidateNode(branch, value, path, branchErrors);
                if (branchErrors.Count == 0) matchCount++;
            }
            if (matchCount != 1)
            {
                violations.Add(matchCount == 0
                    ? $"{path}: did not match any oneOf branch"
                    : $"{path}: matched {matchCount} oneOf branches (expected exactly 1)");
                return;
            }
        }

        if (schema.TryGetProperty("type", out var typeProp) && typeProp.ValueKind == JsonValueKind.String)
        {
            var expected = typeProp.GetString()!;
            if (!MatchesType(expected, value))
            {
                violations.Add($"{path}: expected {expected}, got {DescribeKind(value)}");
                return;
            }
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                ValidateStringConstraints(schema, value.GetString()!, path, violations);
                break;
            case JsonValueKind.Number:
                ValidateNumberConstraints(schema, value.GetDouble(), path, violations);
                break;
            case JsonValueKind.Array:
                ValidateArrayConstraints(schema, value, path, violations);
                break;
            case JsonValueKind.Object:
                ValidateObjectConstraints(schema, value, path, violations);
                break;
        }
    }

    private static void ValidateStringConstraints(JsonElement schema, string text, string path, List<string> violations)
    {
        if (schema.TryGetProperty("minLength", out var minL) && text.Length < minL.GetInt32())
            violations.Add($"{path}: length {text.Length} is less than minLength {minL.GetInt32()}");
        if (schema.TryGetProperty("maxLength", out var maxL) && text.Length > maxL.GetInt32())
            violations.Add($"{path}: length {text.Length} exceeds maxLength {maxL.GetInt32()}");
    }

    private static void ValidateNumberConstraints(JsonElement schema, double num, string path, List<string> violations)
    {
        if (schema.TryGetProperty("minimum", out var minV) && num < minV.GetDouble())
            violations.Add($"{path}: {num} is less than minimum {minV.GetDouble()}");
        if (schema.TryGetProperty("maximum", out var maxV) && num > maxV.GetDouble())
            violations.Add($"{path}: {num} exceeds maximum {maxV.GetDouble()}");
    }

    private static void ValidateArrayConstraints(JsonElement schema, JsonElement arr, string path, List<string> violations)
    {
        var len = arr.GetArrayLength();
        if (schema.TryGetProperty("minItems", out var minI) && len < minI.GetInt32())
            violations.Add($"{path}: item count {len} is less than minItems {minI.GetInt32()}");
        if (schema.TryGetProperty("maxItems", out var maxI) && len > maxI.GetInt32())
            violations.Add($"{path}: item count {len} exceeds maxItems {maxI.GetInt32()}");

        if (schema.TryGetProperty("items", out var itemSchema) && itemSchema.ValueKind == JsonValueKind.Object)
        {
            var idx = 0;
            foreach (var elem in arr.EnumerateArray())
                ValidateNode(itemSchema, elem, $"{path}[{idx++}]", violations);
        }
    }

    private static void ValidateObjectConstraints(JsonElement schema, JsonElement obj, string path, List<string> violations)
    {
        if (schema.TryGetProperty("required", out var reqProp) && reqProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in reqProp.EnumerateArray())
            {
                var key = r.GetString()!;
                if (!obj.TryGetProperty(key, out _))
                    violations.Add($"{path}.{key}: required property is missing");
            }
        }

        var hasProps = schema.TryGetProperty("properties", out var propsProp) && propsProp.ValueKind == JsonValueKind.Object;
        var hasAddl = schema.TryGetProperty("additionalProperties", out var addlProp);

        foreach (var entry in obj.EnumerateObject())
        {
            if (hasProps && propsProp.TryGetProperty(entry.Name, out var propSchema))
                ValidateNode(propSchema, entry.Value, $"{path}.{entry.Name}", violations);
            else if (hasAddl)
            {
                if (addlProp.ValueKind == JsonValueKind.False)
                    violations.Add($"{path}.{entry.Name}: unexpected additional property");
                else if (addlProp.ValueKind == JsonValueKind.Object)
                    ValidateNode(addlProp, entry.Value, $"{path}.{entry.Name}", violations);
            }
        }
    }

    private static bool MatchesType(string expected, JsonElement value) => expected switch
    {
        "string" => value.ValueKind == JsonValueKind.String,
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "null" => value.ValueKind == JsonValueKind.Null,
        "array" => value.ValueKind == JsonValueKind.Array,
        "object" => value.ValueKind == JsonValueKind.Object,
        "number" => value.ValueKind == JsonValueKind.Number && double.IsFinite(value.GetDouble()),
        "integer" => value.ValueKind == JsonValueKind.Number && IsExactInteger(value),
        _ => false
    };

    private static bool IsExactInteger(JsonElement value)
    {
        if (value.TryGetInt64(out _)) return true;
        var d = value.GetDouble();
        return double.IsFinite(d) && Math.Truncate(d) == d;
    }

    private static string DescribeKind(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => "string",
        JsonValueKind.Number => IsExactInteger(el) ? "integer" : "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null => "null",
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        _ => "undefined"
    };

    private static bool JsonDeepEquals(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        switch (a.ValueKind)
        {
            case JsonValueKind.String:
                return string.Equals(a.GetString(), b.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                return a.TryGetDecimal(out var da) && b.TryGetDecimal(out var db)
                    ? da == db
                    : a.GetDouble() == b.GetDouble();
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
                return true;
            case JsonValueKind.Array:
                if (a.GetArrayLength() != b.GetArrayLength()) return false;
                using (var ea = a.EnumerateArray())
                using (var eb = b.EnumerateArray())
                {
                    while (ea.MoveNext() && eb.MoveNext())
                    {
                        if (!JsonDeepEquals(ea.Current, eb.Current)) return false;
                    }
                }
                return true;
            case JsonValueKind.Object:
                var countA = 0;
                foreach (var propA in a.EnumerateObject())
                {
                    countA++;
                    if (!b.TryGetProperty(propA.Name, out var propB) || !JsonDeepEquals(propA.Value, propB))
                        return false;
                }
                var countB = 0;
                foreach (var _ in b.EnumerateObject()) countB++;
                return countA == countB;
            default:
                return false;
        }
    }

    private static void CheckNonNegativeInt(JsonElement node, string keyword, string path, List<string> violations)
    {
        if (!node.TryGetProperty(keyword, out var prop)) return;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out var val) || val < 0)
            violations.Add($"{path}.{keyword}: must be a non-negative integer");
    }

    private static void CheckFiniteNumber(JsonElement node, string keyword, string path, List<string> violations)
    {
        if (!node.TryGetProperty(keyword, out var prop)) return;
        if (prop.ValueKind != JsonValueKind.Number || !double.IsFinite(prop.GetDouble()))
            violations.Add($"{path}.{keyword}: must be a finite number");
    }
}
