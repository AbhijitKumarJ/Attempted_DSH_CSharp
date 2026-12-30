using System.Text.Json;
using Dsh.Core.Session;
using Dsh.Llm.Core;

namespace Dsh.Core.Tools;

/// <summary>
/// Raw <see cref="JsonElement"/>-schema tool definition for wire-defined tools such as
/// structured-output capture and MCP interop (zero CLR reflection).
/// </summary>
public sealed class RawSchemaToolDefinition : IToolDefinition
{
    private readonly Func<JsonElement, ToolRunContext, ValueTask<JsonElement>> _execute;
    private readonly Func<JsonElement, JsonElement, IReadOnlyList<ContentBlock>> _render;
    private readonly Func<JsonElement, bool>? _isConcurrencySafe;

    public string Name { get; }
    public string Description { get; }
    public JsonElement ParameterSchema { get; }
    public JsonElement OutputSchema { get; }
    public bool DeferLoading => false;
    public int? TimeoutMs => null;

    public RawSchemaToolDefinition(
        string name,
        string description,
        JsonElement parameterSchema,
        JsonElement outputSchema,
        Func<JsonElement, ToolRunContext, ValueTask<JsonElement>> execute,
        Func<JsonElement, JsonElement, IReadOnlyList<ContentBlock>> render,
        Func<JsonElement, bool>? isConcurrencySafe = null)
    {
        JsonSchemaValidator.AssertSupportedJsonSchema(parameterSchema);
        JsonSchemaValidator.AssertSupportedJsonSchema(outputSchema);

        Name = name;
        Description = description;
        ParameterSchema = LosslessJson.Snapshot(parameterSchema, $"tool:{name}:parameterSchema");
        OutputSchema = LosslessJson.Snapshot(outputSchema, $"tool:{name}:outputSchema");
        _execute = execute;
        _render = render;
        _isConcurrencySafe = isConcurrencySafe;
    }

    public bool IsConcurrencySafe(JsonElement args)
    {
        try { return _isConcurrencySafe?.Invoke(args) == true; }
        catch { return false; }
    }

    public async ValueTask<ToolInvokeOutcome> InvokeRawAsync(JsonElement arguments, ToolRunContext runContext)
    {
        var (canonical, content) = await ExecuteAndRenderAsync(arguments, runContext).ConfigureAwait(false);
        return new ToolInvokeOutcome(canonical, content);
    }

    public async ValueTask<(JsonElement CanonicalOutput, IReadOnlyList<ContentBlock> Content)> ExecuteAndRenderAsync(
        JsonElement rawArgs,
        ToolRunContext runCtx)
    {
        var snapArgs = LosslessJson.Snapshot(rawArgs, $"tool:{Name}:args");
        var argViolations = JsonSchemaValidator.ValidateValue(ParameterSchema, snapArgs, "arguments");
        if (argViolations.Count > 0)
        {
            throw new HarnessException(
                $"Invalid arguments for '{Name}': {string.Join("; ", argViolations)}",
                ToolErrorCodes.InvalidArguments);
        }

        var rawOut = await _execute(snapArgs, runCtx).ConfigureAwait(false);
        var snapOut = LosslessJson.Snapshot(rawOut, $"tool:{Name}:output");
        var outViolations = JsonSchemaValidator.ValidateValue(OutputSchema, snapOut, "output");
        if (outViolations.Count > 0)
        {
            throw new HarnessException(
                $"Tool '{Name}' returned invalid output: {string.Join("; ", outViolations)}",
                "INVALID_TOOL_OUTPUT");
        }

        return (snapOut, _render(snapArgs, snapOut));
    }
}
