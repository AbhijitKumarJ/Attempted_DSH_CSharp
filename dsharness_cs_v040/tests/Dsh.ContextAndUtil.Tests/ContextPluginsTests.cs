using Cordis.Net;
using Dsh.Cli;
using Dsh.Context;
using Dsh.Core.Agent;
using Dsh.Core.Session;
using Dsh.Core.SystemPrompt;
using Dsh.Llm.Core;
using Dsh.Session.WorkingDirectory;
using Xunit;

namespace Dsh.ContextAndUtil.Tests;

public sealed class ContextPluginsTests
{
    [Fact]
    public async Task ProgressUpdatesPlugin_RegistersExactBehaviorSection()
    {
        var root = new HarnessContext();
        await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig()).AwaitAsync();
        await root.Plugin(new ProgressUpdatesPlugin()).AwaitAsync();

        var svc = root.Get(SystemPromptKeys.SystemPrompt);
        var assembly = await svc.AssembleAsync(new AssembleRequest());
        var section = Assert.Single(assembly.Sections, s => s.Id == "behavior:progress-updates");
        Assert.Equal(
            "Send the user a 1–2 sentence update before starting and at natural checkpoints so they can follow along. Say what you just found or finished, and what you're doing next.",
            section.Content);
    }

    [Fact]
    public void WorkingDirectoryContextPlugin_FormatsJsonEscapedDirectoryWithoutInterpolation()
    {
        var rendered = WorkingDirectoryContextPlugin.FormatContext("/tmp/repo/{{literal}}&a+b");
        Assert.Equal("Current working directory: \"/tmp/repo/{{literal}}&a+b\".", rendered);
    }

    [Fact]
    public async Task WorkingDirectoryContextPlugin_RegistersRequiredContextAndRestoresOnAssemble()
    {
        var workDir = Path.Combine(Path.GetTempPath(), $"dsh-wdc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        try
        {
            var root = new HarnessContext();
            await root.Plugin(new SessionStorePlugin()).AwaitAsync();
            await root.Plugin(new SystemPromptPlugin(), new SystemPromptConfig(IncludeRuntimeContext: false)).AwaitAsync();
            await root.Plugin(new WorkingDirectoryServicePlugin(), new WorkingDirectoryConfig(workDir)).AwaitAsync();
            await root.Plugin(new WorkingDirectoryContextPlugin()).AwaitAsync();

            var svc = root.Get(SystemPromptKeys.SystemPrompt);
            var assembly = await svc.AssembleAsync(new AssembleRequest());
            var ctxSection = Assert.Single(assembly.ContextSections, c => c.Id == WorkingDirectoryContextPlugin.ContextId);
            Assert.True(ctxSection.Required);
            Assert.False(ctxSection.Interpolate);
            Assert.Equal(WorkingDirectoryContextPlugin.FormatContext(workDir), ctxSection.Content);
        }
        finally
        {
            if (Directory.Exists(workDir))
                Directory.Delete(workDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("en", "English", "Thursday")]
    [InlineData("zh", "中文", "星期四")]
    [InlineData("ja", "日本語", "木曜日")]
    [InlineData("es", "español", "Jueves")]
    [InlineData("fr", "français", "Jeudi")]
    [InlineData("de", "Deutsch", "Donnerstag")]
    [InlineData("ru", "русский", "Четверг")]
    [InlineData("pt", "português", "Quinta-feira")]
    public void LatestReminderFormatter_RendersAllEightLanguages(string lang, string expectedName, string expectedWeekday)
    {
        var line = LatestReminderFormatter.Render(DateTimeOffset.UnixEpoch, "UTC", lang);
        Assert.Equal($"1970-01-01,{expectedWeekday},,Web,{expectedName}", line);
    }

    [Fact]
    public void LatestReminderFormatter_FallsBackToEnglish_AndRejectsInvalidTimeZone()
    {
        Assert.Equal("en", LatestReminderFormatter.ResolveLanguage("sv-SE"));
        Assert.Equal("zh", LatestReminderFormatter.ResolveLanguage("zh-CN"));
        Assert.Throws<HarnessException>(() => LatestReminderPlugin.ValidateTimeZone("Invalid/No_Such_Zone"));
    }

    [Fact]
    public async Task LatestReminderPlugin_AppendsReminderOnlyWhenUserMessagePresent()
    {
        var root = new HarnessContext();
        await root.Plugin(
            new LatestReminderPlugin(),
            new LatestReminderConfig(Language: "en", TimeZone: "UTC")).AwaitAsync();

        var userMsg = new UserMessage("u1", [new TextBlock("hi")], new UserMessageSource("user"));
        var toolOnlyMsg = new UserMessage("t1", [new TextBlock("out")], new UserMessageSource("tool"));

        var withUser = await root.Events.WaterfallAsync<PreStepPayload, PreStepDecision>(
            AgentKeys.PreStep,
            new PreStepPayload(null!, [userMsg], 1, 1, new ModelSelection("p", "m"), CancellationToken.None),
            () => ValueTask.FromResult<PreStepDecision>(new PreStepDecision.Enter([userMsg])));
        var enterWithUser = Assert.IsType<PreStepDecision.Enter>(withUser);
        Assert.Equal(2, enterWithUser.Messages.Count);
        Assert.Equal("latest-reminder", enterWithUser.Messages[1].Source.Kind);
        var reminderText = Assert.IsType<TextBlock>(enterWithUser.Messages[1].Content[0]).Text;
        Assert.StartsWith("<system-reminder>\n", reminderText);
        Assert.EndsWith("\n</system-reminder>", reminderText);

        var withoutUser = await root.Events.WaterfallAsync<PreStepPayload, PreStepDecision>(
            AgentKeys.PreStep,
            new PreStepPayload(null!, [toolOnlyMsg], 1, 2, new ModelSelection("p", "m"), CancellationToken.None),
            () => ValueTask.FromResult<PreStepDecision>(new PreStepDecision.Enter([toolOnlyMsg])));
        Assert.Single(Assert.IsType<PreStepDecision.Enter>(withoutUser).Messages);
    }

    [Fact]
    public void DefaultPluginCatalog_RegistersAllThreeOptInContextPlugins()
    {
        var catalog = DefaultPluginCatalog.Create();
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-working-directory-context"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-progress-updates"));
        Assert.NotNull(catalog.Resolve("@deepseek-ai/dsh-latest-reminder"));
    }
}
