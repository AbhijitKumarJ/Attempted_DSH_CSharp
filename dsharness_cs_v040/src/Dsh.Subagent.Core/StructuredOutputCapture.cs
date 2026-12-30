using System.Text.Json;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Core.Tools;
using Dsh.Llm.Core;

namespace Dsh.Subagent.Core;

/// <summary>
/// Single-activation structured-output slot: installs a child-scoped capture tool whose
/// parameter schema is the caller's validated object-rooted schema, and concludes the turn
/// on the first valid submission.
/// </summary>
internal sealed class StructuredOutputCapture
{
    public const string CaptureToolName = "submit_structured_output";
    public const string PromptSectionId = "subagent:structured-output";
    public const int PromptSectionPriority = 900;

    private static readonly JsonElement CaptureOutputSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": { "accepted": { "type": "boolean" } },
          "required": ["accepted"],
          "additionalProperties": false
        }
        """).RootElement.Clone();

    private static readonly JsonElement AcceptedPayload = JsonDocument.Parse("""{"accepted":true}""").RootElement.Clone();

    private readonly JsonElement _schema;
    private readonly Lock _gate = new();
    private JsonElement? _captured;

    public StructuredOutputCapture(JsonElement validatedObjectSchema)
    {
        _schema = LosslessJson.Snapshot(validatedObjectSchema, "subagent:outputSchema");
    }

    public bool TryGetCaptured(out JsonElement value)
    {
        lock (_gate)
        {
            if (_captured is { } v) { value = v; return true; }
            value = default;
            return false;
        }
    }

    /// <summary>Installs the capture tool and guidance inside the child's activation scope.</summary>
    public void Install(HarnessContext childCtx)
    {
        var tool = new RawSchemaToolDefinition(
            name: CaptureToolName,
            description: "Submit the final structured JSON object matching the required output schema and conclude this run. Call this tool once when your work is complete.",
            parameterSchema: _schema,
            outputSchema: CaptureOutputSchema,
            isConcurrencySafe: _ => false,
            execute: (args, runCtx) =>
            {
                var violations = JsonSchemaValidator.ValidateValue(_schema, args, "output");
                if (violations.Count > 0)
                {
                    throw new HarnessException(
                        $"Structured output failed schema validation: {string.Join("; ", violations)}",
                        ToolErrorCodes.InvalidArguments);
                }

                var snapshot = LosslessJson.Snapshot(args, "subagent:capturedOutput");
                lock (_gate)
                {
                    if (_captured is not null)
                    {
                        throw new HarnessException(
                            "Structured output has already been submitted for this run.",
                            ToolErrorCodes.ExecutionFailed);
                    }
                    _captured = snapshot;
                }

                runCtx.ConcludeTurn();
                return ValueTask.FromResult(AcceptedPayload);
            },
            render: (_, _) => [new TextBlock("Structured output accepted and validated. Concluding run.")]);

        if (!childCtx.TryGet(ToolsKeys.Tools, out var tools))
            throw new HarnessException("Structured output capture requires ctx.tools.", SubagentErrorCodes.UnsupportedCapability);
        tools.Register(tool);

        if (childCtx.TryGet(SystemPromptKeys.SystemPrompt, out var sp))
        {
            sp.RegisterSection(new PromptSection(
                Id: PromptSectionId,
                Content: $"""
                    ## Required Structured Output

                    When you finish the task, you MUST submit your final result by calling `{CaptureToolName}` with a JSON object that strictly satisfies this JSON Schema:

                    ```json
                    {_schema.GetRawText()}
                    ```

                    Do not end the run with plain prose alone; the activation fails unless `{CaptureToolName}` succeeds. If validation reports errors, fix the fields and call `{CaptureToolName}` again.
                    """,
                Priority: PromptSectionPriority,
                Interpolate: false));
        }
    }

    /// <summary>Ensures a caller-supplied ToolFilter cannot hide the required capture tool.</summary>
    public static ToolRestriction MergeToolFilter(ToolRestriction filter)
    {
        IReadOnlyList<string>? allow = filter.Allow;
        if (allow is { Count: > 0 } && !allow.Contains(CaptureToolName, StringComparer.Ordinal))
            allow = [.. allow, CaptureToolName];

        IReadOnlyList<string>? deny = filter.Deny;
        if (deny is { Count: > 0 } && deny.Contains(CaptureToolName, StringComparer.Ordinal))
            deny = deny.Where(n => !string.Equals(n, CaptureToolName, StringComparison.Ordinal)).ToList();

        return new ToolRestriction(Allow: allow, Deny: deny);
    }
}
