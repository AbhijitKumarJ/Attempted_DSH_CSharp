using Dsh.Core.ToolExecutor.Ptc;
using Dsh.Core.Tools;
using Dsh.Llm.Core;
using Dsh.Ptc.Runtime;
using Xunit;

namespace Dsh.Ptc.Tests;

public sealed class RendererTests
{
    private static IToolDefinition EchoTool() => ToolBuilder.DefineTool<EchoArgs, EchoOutput>(
        name: "echo",
        description: "Echoes {{literal}} braces.",
        execute: (a, _) => ValueTask.FromResult(new EchoOutput(a.Value)),
        render: (_, o) => [new TextBlock(o.Echoed)],
        isConcurrencySafe: _ => true);

    [Fact]
    public void TypeScriptRenderer_EmitsTypedToolMapsAndPreservesDescription()
    {
        var sdk = TypeScriptSdkRenderer.RenderSdk([EchoTool()], PtcProgramFormat.FunctionBody);

        Assert.Contains("## Writing code for run_code", sdk, StringComparison.Ordinal);
        Assert.Contains("interface ToolArgsMap", sdk, StringComparison.Ordinal);
        Assert.Contains("interface ToolOutputMap", sdk, StringComparison.Ordinal);
        Assert.Contains("echo(args: ToolArgsMap[\"echo\"]): Promise<ToolOutputMap[\"echo\"]>", sdk, StringComparison.Ordinal);
        Assert.Contains("readonly toolName: string", sdk, StringComparison.Ordinal);
        Assert.Contains("Echoes {{literal}} braces.", sdk, StringComparison.Ordinal);
        Assert.Contains("Promise.all", sdk, StringComparison.Ordinal);
    }

    [Fact]
    public void PythonRenderer_EmitsNamedTypedDictsAndProtocol()
    {
        var sdk = PythonSdkRenderer.RenderSdk([EchoTool()], PtcProgramFormat.FunctionBody);

        Assert.Contains("class EchoArgs(TypedDict):", sdk, StringComparison.Ordinal);
        Assert.Contains("class EchoOutput(TypedDict):", sdk, StringComparison.Ordinal);
        Assert.Contains("async def echo(self, args: EchoArgs) -> EchoOutput:", sdk, StringComparison.Ordinal);
        Assert.Contains("class Tools(Protocol):", sdk, StringComparison.Ordinal);
        Assert.Contains("asyncio.gather", sdk, StringComparison.Ordinal);
        Assert.Contains("Echoes {{literal}} braces.", sdk, StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaProjections_MapPrimitivesArraysAndObjects()
    {
        var tool = EchoTool();
        var argsSchema = tool.ParameterSchema.GetProperty("properties").GetProperty("value");
        var outSchema = tool.OutputSchema.GetProperty("properties").GetProperty("echoed");

        Assert.Equal("string", argsSchema.GetProperty("type").GetString());
        Assert.Equal("string", TypeScriptSdkRenderer.JsonSchemaToTs(argsSchema));
        Assert.Equal("str", PythonSdkRenderer.JsonSchemaToPy(argsSchema));
        Assert.Equal("string", TypeScriptSdkRenderer.JsonSchemaToTs(outSchema));
        Assert.Equal("str", PythonSdkRenderer.JsonSchemaToPy(outSchema));
    }
}
