using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dsh.Core.Tools;
using Dsh.Ptc.Runtime;

namespace Dsh.Core.ToolExecutor.Ptc;

/// <summary>Deterministic projection of tool schemas into TypeScript SDK declarations.</summary>
public static partial class TypeScriptSdkRenderer
{
    public static string RenderSdk(IReadOnlyList<IToolDefinition> tools, PtcProgramFormat programFormat)
    {
        var sb = new StringBuilder();
        var programDesc = programFormat == PtcProgramFormat.FunctionBody
            ? "the body of an async TypeScript function (erasable syntax only — no `enum` or namespaces; type annotations are advisory, the code runs type-stripped)"
            : "the program to execute";

        var outputRule = programFormat == PtcProgramFormat.FunctionBody
            ? "Emit results with `return` and/or `console.log(...)`. Only what you print or return is program output."
            : "Only values emitted as program output enter the conversation.";

        sb.AppendLine("## Writing code for run_code");
        sb.AppendLine();
        sb.AppendLine(
            $"`run_code` takes two required arguments: `code`, {programDesc}, and `description`, a short summary of what the program does. " +
            "The declarations below are SDK bindings for this program. A declaration does not make its name a directly callable tool; " +
            "only names supplied as separate tool schemas may be called directly.");

        if (tools.Any(t => string.Equals(t.Name, "bash", StringComparison.Ordinal)))
        {
            var exampleCode = programFormat == PtcProgramFormat.FunctionBody
                ? "return await tools.bash({ command: 'pwd' })"
                : "console.log(await tools.bash({ command: 'pwd' }))";
            sb.AppendLine();
            sb.AppendLine($"Example: `run_code({{ code: \"{exampleCode}\", description: \"Show current directory\" }})`");
        }

        sb.AppendLine();
        sb.AppendLine("Inside the program:");
        sb.AppendLine("- Call tools as `await tools.name(args)` — quoted access for exotic names: `tools[\"my-tool\"](args)`. Every call resolves to the tool's typed canonical JSON value. Tool arguments must be lossless JSON.");
        sb.AppendLine("- A FAILED tool call rejects with `ToolCallError`, whose `toolName` identifies the failed tool and whose `message` is human-readable — `try/catch` it to handle and continue.");
        sb.AppendLine("- Independent read-only calls MAY overlap under `Promise.all` (safe calls run concurrently; mutating calls run alone, in submission order). Sequence dependent work with `await`.");
        sb.AppendLine($"- {outputRule} A successful tool result containing an image is attached after the run so you can inspect it on the next step; every other intermediate result stays out of the conversation, so extract just what you need.");
        sb.AppendLine();
        sb.AppendLine("Program-only SDK bindings:");
        sb.AppendLine();
        sb.AppendLine("```ts");
        sb.AppendLine("type JsonPrimitive = string | number | boolean | null;");
        sb.AppendLine("type JsonValue = JsonPrimitive | JsonValue[] | { [key: string]: JsonValue };");
        sb.AppendLine();
        sb.AppendLine("declare class ToolCallError extends Error {");
        sb.AppendLine("  readonly toolName: string;");
        sb.AppendLine("}");
        sb.AppendLine();

        sb.AppendLine("interface ToolArgsMap {");
        foreach (var tool in tools)
            sb.AppendLine($"  {FormatPropertyKey(tool.Name)}: {JsonSchemaToTs(tool.ParameterSchema, 2)};");
        sb.AppendLine("}");
        sb.AppendLine();

        sb.AppendLine("interface ToolOutputMap {");
        foreach (var tool in tools)
            sb.AppendLine($"  {FormatPropertyKey(tool.Name)}: {JsonSchemaToTs(tool.OutputSchema, 2)};");
        sb.AppendLine("}");
        sb.AppendLine();

        sb.AppendLine("declare const tools: {");
        foreach (var tool in tools)
        {
            if (!string.IsNullOrWhiteSpace(tool.Description))
            {
                sb.AppendLine("  /**");
                foreach (var line in tool.Description.Replace("\r\n", "\n").Split('\n'))
                    sb.AppendLine($"   * {line.Replace("*/", "* /")}");
                sb.AppendLine("   */");
            }

            var nameLiteral = JsonSerializer.Serialize(tool.Name, PtcExecutorJsonContext.Default.String);
            sb.AppendLine($"  {FormatPropertyKey(tool.Name)}(args: ToolArgsMap[{nameLiteral}]): Promise<ToolOutputMap[{nameLiteral}]>;");
        }
        sb.AppendLine("};");
        sb.Append("```");

        return sb.ToString();
    }

    public static string JsonSchemaToTs(JsonElement schema, int indent = 0)
    {
        if (schema.ValueKind != JsonValueKind.Object)
            return "JsonValue";

        if (schema.TryGetProperty("const", out var constVal))
            return FormatLiteral(constVal);

        if (schema.TryGetProperty("enum", out var enumVal) && enumVal.ValueKind == JsonValueKind.Array && enumVal.GetArrayLength() > 0)
            return string.Join(" | ", enumVal.EnumerateArray().Select(FormatLiteral));

        if (schema.TryGetProperty("oneOf", out var oneOf) && oneOf.ValueKind == JsonValueKind.Array && oneOf.GetArrayLength() > 0)
            return string.Join(" | ", oneOf.EnumerateArray().Select(s => JsonSchemaToTs(s, indent)));

        if (schema.TryGetProperty("anyOf", out var anyOf) && anyOf.ValueKind == JsonValueKind.Array && anyOf.GetArrayLength() > 0)
            return string.Join(" | ", anyOf.EnumerateArray().Select(s => JsonSchemaToTs(s, indent)));

        if (schema.TryGetProperty("type", out var typeEl))
        {
            if (typeEl.ValueKind == JsonValueKind.Array)
            {
                var branches = new List<string>();
                foreach (var t in typeEl.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.String)
                        branches.Add(RenderPrimitiveOrComposite(t.GetString()!, schema, indent));
                }
                return branches.Count > 0 ? string.Join(" | ", branches.Distinct(StringComparer.Ordinal)) : "JsonValue";
            }

            if (typeEl.ValueKind == JsonValueKind.String)
                return RenderPrimitiveOrComposite(typeEl.GetString()!, schema, indent);
        }

        if (schema.TryGetProperty("properties", out _))
            return RenderObject(schema, indent);

        return "JsonValue";
    }

    private static string RenderPrimitiveOrComposite(string typeName, JsonElement schema, int indent) => typeName switch
    {
        "string" => "string",
        "number" or "integer" => "number",
        "boolean" => "boolean",
        "null" => "null",
        "array" => RenderArray(schema, indent),
        "object" => RenderObject(schema, indent),
        _ => "JsonValue"
    };

    private static string RenderArray(JsonElement schema, int indent)
    {
        if (!schema.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Object)
            return "JsonValue[]";

        var inner = JsonSchemaToTs(items, indent);
        return inner.Contains(" | ", StringComparison.Ordinal) ? $"({inner})[]" : $"{inner}[]";
    }

    private static string RenderObject(JsonElement schema, int indent)
    {
        var hasProps = schema.TryGetProperty("properties", out var props)
            && props.ValueKind == JsonValueKind.Object
            && props.EnumerateObject().Any();

        var additionalFalse = schema.TryGetProperty("additionalProperties", out var addl)
            && addl.ValueKind == JsonValueKind.False;

        if (!hasProps)
            return additionalFalse ? "Record<string, never>" : "Record<string, JsonValue>";

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in reqEl.EnumerateArray())
            {
                if (r.ValueKind == JsonValueKind.String && r.GetString() is { } rs)
                    required.Add(rs);
            }
        }

        var pad = new string(' ', indent);
        var childPad = new string(' ', indent + 2);
        var sb = new StringBuilder();
        sb.AppendLine("{");

        foreach (var prop in props.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object
                && prop.Value.TryGetProperty("description", out var descEl)
                && descEl.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(descEl.GetString()))
            {
                sb.AppendLine($"{childPad}/** {descEl.GetString()!.Replace("*/", "* /")} */");
            }

            var opt = required.Contains(prop.Name) ? "" : "?";
            sb.AppendLine($"{childPad}{FormatPropertyKey(prop.Name)}{opt}: {JsonSchemaToTs(prop.Value, indent + 2)};");
        }

        sb.Append($"{pad}}}");
        return sb.ToString();
    }

    private static string FormatLiteral(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => JsonSerializer.Serialize(el.GetString()!, PtcExecutorJsonContext.Default.String),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => el.GetRawText(),
        _ => "JsonValue"
    };

    private static string FormatPropertyKey(string name) =>
        ValidJsIdentifier().IsMatch(name)
            ? name
            : JsonSerializer.Serialize(name, PtcExecutorJsonContext.Default.String);

    [GeneratedRegex(@"^[A-Za-z_$][A-Za-z0-9_$]*$")]
    private static partial Regex ValidJsIdentifier();
}
