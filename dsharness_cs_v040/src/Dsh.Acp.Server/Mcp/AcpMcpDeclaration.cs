using System.Text.Json;
using Dsh.Acp.Server;

namespace Dsh.Acp.Server.Mcp;

public abstract record AcpMcpServerDeclaration(string Name);

public sealed record AcpStdioMcpDeclaration(
    string Name,
    string Command,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Env) : AcpMcpServerDeclaration(Name);

public sealed record AcpHttpMcpDeclaration(
    string Name,
    Uri Url,
    IReadOnlyDictionary<string, string> Headers) : AcpMcpServerDeclaration(Name);

public static class AcpMcpDeclarationParser
{
    public static IReadOnlyList<AcpMcpServerDeclaration> ParseAll(
        IReadOnlyList<JsonElement> rawDeclarations,
        int maxServers = 16)
    {
        if (rawDeclarations.Count > maxServers)
            throw new AcpRpcException(-32602, $"Too many MCP servers declared ({rawDeclarations.Count}); maximum allowed is {maxServers}.");

        var parsed = new List<AcpMcpServerDeclaration>(rawDeclarations.Count);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < rawDeclarations.Count; i++)
        {
            var decl = ParseOne(rawDeclarations[i], i);
            if (!seenNames.Add(decl.Name))
                throw new AcpRpcException(-32602, $"Duplicate MCP server name '{decl.Name}' in mcpServers.");
            parsed.Add(decl);
        }

        return parsed;
    }

    private static AcpMcpServerDeclaration ParseOne(JsonElement el, int index)
    {
        if (el.ValueKind != JsonValueKind.Object)
            throw new AcpRpcException(-32602, $"mcpServers[{index}] must be a JSON object.");

        var name = ReadRequiredNonEmptyString(el, "name", index);
        var type = el.TryGetProperty("type", out var typeProp) && typeProp.ValueKind != JsonValueKind.Null
            ? RequireString(typeProp, $"mcpServers[{index}].type")
            : "stdio";

        return type switch
        {
            "stdio" => ParseStdio(el, name, index),
            "http" => ParseHttp(el, name, index),
            "sse" => throw new AcpRpcException(-32602, $"mcpServers[{index}] ('{name}'): legacy 'sse' MCP transport is not supported; use Streamable 'http' or 'stdio'."),
            _ => throw new AcpRpcException(-32602, $"mcpServers[{index}] ('{name}'): unsupported MCP transport type '{type}'.")
        };
    }

    private static AcpStdioMcpDeclaration ParseStdio(JsonElement el, string name, int index)
    {
        var command = ReadRequiredNonEmptyString(el, "command", index);

        var hasSep = command.Contains(Path.DirectorySeparatorChar) || command.Contains(Path.AltDirectorySeparatorChar);
        if (hasSep && !Path.IsPathRooted(command))
        {
            throw new AcpRpcException(
                -32602,
                $"mcpServers[{index}] ('{name}'): relative command path '{command}' with directory separators is not allowed; provide an absolute path or bare PATH name.");
        }

        var args = new List<string>();
        if (el.TryGetProperty("args", out var argsProp) && argsProp.ValueKind != JsonValueKind.Null)
        {
            if (argsProp.ValueKind != JsonValueKind.Array)
                throw new AcpRpcException(-32602, $"mcpServers[{index}].args must be an array of strings.");
            foreach (var item in argsProp.EnumerateArray())
                args.Add(RequireString(item, $"mcpServers[{index}].args[]"));
        }

        var env = ParseNameValuePairs(el, "env", index, StringComparer.Ordinal);
        return new AcpStdioMcpDeclaration(name, command, args, env);
    }

    private static AcpHttpMcpDeclaration ParseHttp(JsonElement el, string name, int index)
    {
        var rawUrl = ReadRequiredNonEmptyString(el, "url", index);
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new AcpRpcException(-32602, $"mcpServers[{index}] ('{name}'): url must be an absolute http:// or https:// URI.");
        }

        var headers = ParseNameValuePairs(el, "headers", index, StringComparer.OrdinalIgnoreCase);
        return new AcpHttpMcpDeclaration(name, uri, headers);
    }

    private static Dictionary<string, string> ParseNameValuePairs(
        JsonElement el,
        string propName,
        int index,
        StringComparer comparer)
    {
        var map = new Dictionary<string, string>(comparer);
        if (!el.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return map;

        if (prop.ValueKind != JsonValueKind.Array)
            throw new AcpRpcException(-32602, $"mcpServers[{index}].{propName} must be an array of {{ name, value }} objects.");

        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new AcpRpcException(-32602, $"mcpServers[{index}].{propName} entries must be objects.");

            var k = ReadRequiredNonEmptyString(item, "name", index);
            if (!item.TryGetProperty("value", out var vProp) || vProp.ValueKind != JsonValueKind.String)
                throw new AcpRpcException(-32602, $"mcpServers[{index}].{propName}['{k}'] requires a string 'value'.");

            map[k] = vProp.GetString()!;
        }

        return map;
    }

    private static string ReadRequiredNonEmptyString(JsonElement obj, string propName, int index)
    {
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind != JsonValueKind.String)
            throw new AcpRpcException(-32602, $"mcpServers[{index}].{propName} is required and must be a string.");

        var val = prop.GetString()!;
        if (string.IsNullOrWhiteSpace(val))
            throw new AcpRpcException(-32602, $"mcpServers[{index}].{propName} must be non-empty.");
        return val;
    }

    private static string RequireString(JsonElement prop, string field) =>
        prop.ValueKind == JsonValueKind.String
            ? prop.GetString()!
            : throw new AcpRpcException(-32602, $"{field} must be a string.");
}
