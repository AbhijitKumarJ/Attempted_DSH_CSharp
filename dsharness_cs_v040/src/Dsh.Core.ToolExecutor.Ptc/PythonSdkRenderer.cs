using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dsh.Core.Tools;
using Dsh.Ptc.Runtime;

namespace Dsh.Core.ToolExecutor.Ptc;

/// <summary>Deterministic projection of tool schemas into Python SDK declarations.</summary>
public static partial class PythonSdkRenderer
{
    private sealed class RenderState
    {
        public List<string> Classes { get; } = [];
        public HashSet<string> UsedClassNames { get; } = new(StringComparer.Ordinal);
        public HashSet<string> TypingImports { get; } = new(StringComparer.Ordinal);

        public string AllocateClassName(string baseName)
        {
            var sanitized = ToPascalCase(baseName);
            if (string.IsNullOrEmpty(sanitized)) sanitized = "Model";
            if (UsedClassNames.Add(sanitized)) return sanitized;

            var idx = 2;
            while (!UsedClassNames.Add($"{sanitized}{idx}")) idx++;
            return $"{sanitized}{idx}";
        }
    }

    public static string RenderSdk(IReadOnlyList<IToolDefinition> tools, PtcProgramFormat programFormat)
    {
        var state = new RenderState();
        var methodLines = new List<string>();

        foreach (var tool in tools)
        {
            var pascal = ToPascalCase(tool.Name);
            var argType = RenderType(tool.ParameterSchema, $"{pascal}Args", state);
            var outType = RenderType(tool.OutputSchema, $"{pascal}Output", state);

            var doc = string.IsNullOrWhiteSpace(tool.Description)
                ? null
                : tool.Description.Replace("\"\"\"", "\\\"\\\"\\\"").Trim();

            var methodName = ValidPyIdentifier().IsMatch(tool.Name) ? tool.Name : $"_tool_{pascal}";
            var sbMethod = new StringBuilder();
            sbMethod.AppendLine($"    async def {methodName}(self, args: {argType}) -> {outType}:");
            if (doc is not null)
                sbMethod.AppendLine($"        \"\"\"{doc}\"\"\"");
            sbMethod.Append("        ...");
            methodLines.Add(sbMethod.ToString());
        }

        var sb = new StringBuilder();
        sb.AppendLine("## Writing code for run_code");
        sb.AppendLine();
        sb.AppendLine(
            "`run_code` takes two required arguments: `code`, the Python program to execute, and `description`, a short summary of what the program does. " +
            "The declarations below are SDK bindings for this program. A declaration does not make its name a directly callable tool; " +
            "only names supplied as separate tool schemas may be called directly.");
        sb.AppendLine();
        sb.AppendLine("Inside the program:");
        sb.AppendLine("- Call tools as `await tools.name(args)`. Every call resolves to the tool's typed canonical JSON value.");
        sb.AppendLine("- A FAILED tool call raises `ToolCallError`, whose `toolName` identifies the failed tool and whose `message` is human-readable.");
        sb.AppendLine("- Independent read-only calls may overlap with `asyncio.gather(...)`; mutating calls run alone in submission order.");
        sb.AppendLine("- Only values emitted as program output enter the conversation. Successful image-bearing results are attached automatically after the run.");
        sb.AppendLine();
        sb.AppendLine("Program-only SDK bindings:");
        sb.AppendLine();
        sb.AppendLine("```python");

        var imports = state.TypingImports.OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (!imports.Contains("Protocol")) imports.Add("Protocol");
        imports.Sort(StringComparer.Ordinal);
        sb.AppendLine($"from typing import {string.Join(", ", imports)}");
        sb.AppendLine();
        sb.AppendLine("class ToolCallError(Exception):");
        sb.AppendLine("    toolName: str");
        sb.AppendLine();

        foreach (var cls in state.Classes)
        {
            sb.AppendLine(cls);
            sb.AppendLine();
        }

        sb.AppendLine("class Tools(Protocol):");
        sb.AppendLine(methodLines.Count == 0 ? "    pass" : string.Join("\n\n", methodLines));

        sb.AppendLine();
        sb.AppendLine("tools: Tools");
        sb.Append("```");
        return sb.ToString();
    }

    public static string JsonSchemaToPy(JsonElement schema) =>
        RenderType(schema, string.Empty, new RenderState(), allowTypedDict: false);

    private static string RenderType(JsonElement schema, string hintName, RenderState state, bool allowTypedDict = true)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return AddAny(state);

        if (schema.TryGetProperty("const", out var constVal))
        {
            state.TypingImports.Add("Literal");
            return $"Literal[{FormatPyLiteral(constVal)}]";
        }

        if (schema.TryGetProperty("enum", out var enumVal) && enumVal.ValueKind == JsonValueKind.Array && enumVal.GetArrayLength() > 0)
        {
            state.TypingImports.Add("Literal");
            return $"Literal[{string.Join(", ", enumVal.EnumerateArray().Select(FormatPyLiteral))}]";
        }

        if (schema.TryGetProperty("oneOf", out var oneOf) && oneOf.ValueKind == JsonValueKind.Array && oneOf.GetArrayLength() > 0)
            return string.Join(" | ", oneOf.EnumerateArray().Select((s, i) => RenderType(s, $"{hintName}Option{i + 1}", state, allowTypedDict)));

        if (schema.TryGetProperty("anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array && anyOf.GetArrayLength() > 0)
            return string.Join(" | ", anyOf.EnumerateArray().Select((s, i) => RenderType(s, $"{hintName}Option{i + 1}", state, allowTypedDict)));

        if (schema.TryGetProperty("type", out var typeEl))
        {
            if (typeEl.ValueKind == JsonValueKind.Array)
            {
                var branches = new List<string>();
                foreach (var t in typeEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String)
                        branches.Add(RenderByTypeName(t.GetString()!, schema, hintName, state, allowTypedDict));
                }
                return branches.Count > 0 ? string.Join(" | ", branches.Distinct(StringComparer.Ordinal)) : "Any";
            }

            if (typeEl.ValueKind == JsonValueKind.String)
                return RenderByTypeName(typeEl.GetString()!, schema, hintName, state, allowTypedDict);
        }

        if (schema.TryGetProperty("properties", out _))
            return RenderObject(schema, hintName, state, allowTypedDict);

        return AddAny(state);
    }

    private static string RenderByTypeName(string typeName, JsonElement schema, string hintName, RenderState state, bool allowTypedDict) => typeName switch
    {
        "string" => "str",
        "integer" => "int",
        "number" => "float",
        "boolean" => "bool",
        "null" => "None",
        "array" => RenderArray(schema, hintName, state, allowTypedDict),
        "object" => RenderObject(schema, hintName, state, allowTypedDict),
        _ => AddAny(state)
    };

    private static string RenderArray(JsonElement schema, string hintName, RenderState state, bool allowTypedDict)
    {
        if (!schema.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Object)
            return $"list[{AddAny(state)}]";

        return $"list[{RenderType(items, $"{hintName}Item", state, allowTypedDict)}]";
    }

    private static string RenderObject(JsonElement schema, string hintName, RenderState state, bool allowTypedDict)
    {
        var hasProps = schema.TryGetProperty("properties", out var props)
            && props.ValueKind == JsonValueKind.Object
            && props.EnumerateObject().Any();

        var additionalFalse = schema.TryGetProperty("additionalProperties", out var addl)
            && addl.ValueKind == JsonValueKind.False;

        if (!allowTypedDict || (!hasProps && !additionalFalse))
            return $"dict[str, {AddAny(state)}]";

        state.TypingImports.Add("TypedDict");
        var className = state.AllocateClassName(hintName);

        if (!hasProps)
        {
            // Closed empty object -> empty TypedDict, never permissive dict[str, Any].
            state.Classes.Add($"class {className}(TypedDict):\n    pass");
            return className;
        }

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in reqEl.EnumerateArray())
            {
                if (r.ValueKind == JsonValueKind.String && r.GetString() is { } rs)
                    required.Add(rs);
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine($"class {className}(TypedDict):");
        foreach (var prop in props.EnumerateObject())
        {
            var fieldType = RenderType(prop.Value, $"{className}{ToPascalCase(prop.Name)}", state, allowTypedDict: true);
            if (!required.Contains(prop.Name))
            {
                state.TypingImports.Add("NotRequired");
                fieldType = $"NotRequired[{fieldType}]";
            }

            var comment = prop.Value.ValueKind == JsonValueKind.Object
                && prop.Value.TryGetProperty("description", out var d)
                && d.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(d.GetString())
                    ? $"  # {d.GetString()!.Replace("\r", " ").Replace("\n", " ")}"
                    : string.Empty;

            sb.AppendLine($"    {prop.Name}: {fieldType}{comment}");
        }

        state.Classes.Add(sb.ToString().TrimEnd());
        return className;
    }

    private static string AddAny(RenderState state)
    {
        state.TypingImports.Add("Any");
        return "Any";
    }

    private static string FormatPyLiteral(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => JsonSerializer.Serialize(el.GetString()!, PtcExecutorJsonContext.Default.String),
        JsonValueKind.True => "True",
        JsonValueKind.False => "False",
        JsonValueKind.Null => "None",
        JsonValueKind.Number => el.GetRawText(),
        _ => "None"
    };

    private static string ToPascalCase(string raw)
    {
        var parts = NonAlnum().Split(raw);
        var sb = new StringBuilder();
        foreach (var p in parts)
        {
            if (p.Length == 0) continue;
            sb.Append(char.ToUpperInvariant(p[0]));
            if (p.Length > 1) sb.Append(p[1..]);
        }
        return sb.ToString();
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex ValidPyIdentifier();

    [GeneratedRegex(@"[^A-Za-z0-9]+")]
    private static partial Regex NonAlnum();
}
