using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cordis.Net;
using Dsh.Core.Session;
using Dsh.Headless;
using Dsh.Llm.Core;
using Xunit;

namespace Dsh.Headless.Tests;

public sealed class HeadlessContractTests
{
    [Fact]
    public void StartupParse_WhitespacePositional_FailsEvenWhenStdinRedirected()
    {
        var ok = HeadlessStartupPlugin.TryParse(["   "], stdinIsTty: false, out _, out var help, out var err);
        Assert.False(ok);
        Assert.False(help);
        Assert.Contains("a task is required", err);
    }

    [Fact]
    public void StartupParse_DashMixedWithWords_IsRejected()
    {
        var ok = HeadlessStartupPlugin.TryParse(["-", "extra"], stdinIsTty: false, out _, out _, out var err);
        Assert.False(ok);
        Assert.Equal("- must be the only task argument", err);
    }

    [Fact]
    public void StartupParse_SessionIdPreservesExactWhitespace_AndDeduplicatesAddDir()
    {
        var abs1 = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "dsh-dir-1"));
        var abs2 = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "dsh-dir-2"));

        var ok = HeadlessStartupPlugin.TryParse(
            ["--json", "--session-id", "  sess-opaque  ", "--add-dir", abs1, "--add-dir", abs2, "--add-dir", abs1, "fix", "tests"],
            stdinIsTty: true,
            out var parsed,
            out var help,
            out var err);

        Assert.True(ok, err);
        Assert.False(help);
        Assert.Equal("fix tests", parsed!.Task);
        Assert.Equal("  sess-opaque  ", parsed.SessionId);
        Assert.True(parsed.Json);
        Assert.Equal(new[] { abs1, abs2 }, parsed.AdditionalWritableRoots);
    }

    [Fact]
    public async Task StartupPlugin_JsonUsageError_EmitsErrorEventOnStdoutAndExits1()
    {
        var ctx = new HarnessContext();
        await using var fiber = ctx.Fiber;
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        int? exitCode = null;

        ctx.Provide(HeadlessKeys.CmdlineArgs, (IReadOnlyList<string>)["--json", "--unknown-flag"]);
        ctx.Provide(HeadlessKeys.Io, new HeadlessIo(
            stdout, stderr, _ => Task.FromResult(""), () => true, c => exitCode = c));

        await new HeadlessStartupPlugin().ApplyAsync(ctx, null);

        Assert.Equal(1, exitCode);
        Assert.Empty(stderr.ToString());
        using var doc = JsonDocument.Parse(stdout.ToString().Trim());
        Assert.Equal("error", doc.RootElement.GetProperty("type").GetString());
        Assert.Contains("unknown option", doc.RootElement.GetProperty("message").GetString());
    }

    [Fact]
    public void AssertAdoptable_RejectsPresetMalformedPresetSubagentAndWrongCwd()
    {
        var baseHeader = new SessionHeader("s1", "/repo");

        var badEvent = new SessionEvent(0, DateTime.UtcNow.Ticks, "agent-preset/selected",
            JsonDocument.Parse("""{"agentPreset":""}""").RootElement.Clone());
        Assert.Throws<InvalidOperationException>(() =>
            HeadlessRunnerPlugin.AssertAdoptable(baseHeader, [badEvent], "s1", "/repo"));

        var presetEvent = new SessionEvent(0, DateTime.UtcNow.Ticks, "agent-preset/selected",
            JsonDocument.Parse("""{"agentPreset":"coder"}""").RootElement.Clone());
        Assert.Throws<InvalidOperationException>(() =>
            HeadlessRunnerPlugin.AssertAdoptable(baseHeader, [presetEvent], "s1", "/repo"));

        var subHeader = baseHeader with { Origin = "subagent" };
        Assert.Throws<InvalidOperationException>(() =>
            HeadlessRunnerPlugin.AssertAdoptable(subHeader, [], "s1", "/repo"));

        Assert.Throws<InvalidOperationException>(() =>
            HeadlessRunnerPlugin.AssertAdoptable(baseHeader, [], "s1", "/other"));

        HeadlessRunnerPlugin.AssertAdoptable(baseHeader, [], "s1", "/repo");
    }

    [Fact]
    public void JsonLineBounder_Caps8KiBStrings_OverflowArgs_And32KiBLines()
    {
        Assert.Equal("{}", HeadlessJsonProjection.ProjectToolArguments("").ToJsonString());
        var overflow = HeadlessJsonProjection.ProjectToolArguments("""{"n":1e400}""");
        Assert.Equal("""{"n":1e400}""", overflow.GetValue<string>());

        var bigEmoji = string.Concat(Enumerable.Repeat("🔥", 3000));
        var line = JsonLineBounder.BoundObjectLine(new JsonObject
        {
            ["type"] = "text",
            ["text"] = bigEmoji
        });

        using var doc = JsonDocument.Parse(line);
        Assert.True(doc.RootElement.GetProperty("truncated").GetBoolean());
        var cut = doc.RootElement.GetProperty("text").GetString()!;
        Assert.True(Encoding.UTF8.GetByteCount(cut) <= JsonLineBounder.DefaultMaxStringBytes);
        Assert.EndsWith("🔥", cut);

        var hugeObj = new JsonObject { ["type"] = "tool_call", ["name"] = "bash" };
        var args = new JsonObject();
        for (var i = 0; i < 12; i++)
            args[$"k{i}"] = new string('x', 5000);
        hugeObj["arguments"] = args;

        var boundedLine = JsonLineBounder.BoundObjectLine(hugeObj);
        Assert.True(Encoding.UTF8.GetByteCount(boundedLine) + 1 <= JsonLineBounder.MaxLineBytes);
        using var boundedDoc = JsonDocument.Parse(boundedLine);
        Assert.True(boundedDoc.RootElement.GetProperty("truncated").GetBoolean());
        Assert.False(boundedDoc.RootElement.TryGetProperty("arguments", out _));
        Assert.Equal("bash", boundedDoc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public void SummarizeOwnedInterval_UnclosedFinalTurn_DoesNotInheritEarlierCompletedReason()
    {
        var ctx = new HarnessContext();
        var store = new SessionStore(ctx);
        var session = store.Create("sum-1", new CreateSessionOptions(Cwd: "/repo"));

        session.Append(SessionEventTypes.TurnStart, new TurnStartData(1));
        session.Append(SessionEventTypes.AssistantMessage, new AssistantMessageEventData(
            new AssistantMessage("a1", [new TextBlock("turn 1 done")]), 1, 0),
            new SurfaceIntent(SurfaceOp.Append));
        session.Append(SessionEventTypes.TurnEnd, new TurnEndData(1, new TurnEndReason("completed")));

        session.Append(SessionEventTypes.TurnStart, new TurnStartData(2));

        var outcome = HeadlessRunnerPlugin.SummarizeOwnedInterval(session, firstSeq: 0);
        Assert.Equal("turn 1 done", outcome.Text);
        Assert.Null(outcome.Reason);
    }
}
