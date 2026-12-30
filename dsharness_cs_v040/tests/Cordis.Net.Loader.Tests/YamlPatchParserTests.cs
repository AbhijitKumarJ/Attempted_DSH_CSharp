using Cordis.Net.Loader;
using Xunit;

namespace Cordis.Net.Loader.Tests;

public sealed class YamlPatchParserTests
{
    [Fact]
    public void Parse_BlankOrEmptyYaml_ReturnsEmptyList()
    {
        Assert.Empty(YamlPatchParser.Parse("", "empty"));
        Assert.Empty(YamlPatchParser.Parse("   \n# comment\n", "comment-only"));
    }

    [Fact]
    public void Parse_PreservesExpressionTagsInConfigAndDisabledWithoutEvaluating()
    {
        var yaml = """
            - insert:
                - id: web
                  name: '@dsh/webserver'
                  inject: [webStartup]
                  disabled: !platform win32
                  config:
                    port: !ctx webStartup.port ?? 3080
                    apiKey: !env DEEPSEEK_API_KEY
                    home: !path sessions
                    cwd: !cwd
                    window: !!js Number(process.env.DSH_CONTEXT_WINDOW ?? 1000000)
                    tags: [a, "123", true]
            - id: web
              disabled: null
              config:
                enabled: false
            """;

        var ops = YamlPatchParser.Parse(yaml, "test-layer");
        Assert.Equal(2, ops.Count);

        var insertRow = Assert.Single(ops[0].Insert!);
        Assert.Equal("web", insertRow.Id);
        Assert.Equal("@dsh/webserver", insertRow.Name);
        Assert.Equal(["webStartup"], insertRow.Inject);
        Assert.Equal(new ConfigExpression("!platform", "win32"), insertRow.Disabled);

        var cfg = Assert.IsType<ConfigMap>(insertRow.Config);
        Assert.Equal(new ConfigExpression("!ctx", "webStartup.port ?? 3080"), cfg.Entries["port"]);
        Assert.Equal(new ConfigExpression("!env", "DEEPSEEK_API_KEY"), cfg.Entries["apiKey"]);
        Assert.Equal(new ConfigExpression("!path", "sessions"), cfg.Entries["home"]);
        Assert.Equal(new ConfigExpression("!cwd", ""), cfg.Entries["cwd"]);
        Assert.Equal(new ConfigExpression("!!js", "Number(process.env.DSH_CONTEXT_WINDOW ?? 1000000)"), cfg.Entries["window"]);

        var tags = Assert.IsType<ConfigList>(cfg.Entries["tags"]);
        Assert.Equal([new ConfigString("a"), new ConfigString("123"), new ConfigBool(true)], tags.Items);

        Assert.Equal("web", ops[1].TargetId);
        Assert.True(ops[1].HasDisabled);
        Assert.Same(ConfigNull.Instance, ops[1].Disabled);
        Assert.True(ops[1].HasConfig);
    }

    [Fact]
    public void Parse_TreatsUnquotedNonFiniteNumbersAsStrings()
    {
        var yaml = """
            - insert:
                - id: nums
                  name: '@dsh/nums'
                  config:
                    nanText: NaN
                    infText: Infinity
                    negInfText: -Infinity
                    finite: 42.5
            """;

        var ops = YamlPatchParser.Parse(yaml, "nums");
        var cfg = Assert.IsType<ConfigMap>(ops[0].Insert![0].Config);

        Assert.Equal(new ConfigString("NaN"), cfg.Entries["nanText"]);
        Assert.Equal(new ConfigString("Infinity"), cfg.Entries["infText"]);
        Assert.Equal(new ConfigString("-Infinity"), cfg.Entries["negInfText"]);
        Assert.Equal(new ConfigNumber(42.5), cfg.Entries["finite"]);
    }

    [Theory]
    [InlineData("- insert:\n    - id: !env BAD\n      name: '@dsh/x'")]
    [InlineData("- insert:\n    - id: x\n      name: !!js process.env.NAME")]
    [InlineData("- insert:\n    - id: x\n      name: '@dsh/x'\n      inject: [!env SVC]")]
    [InlineData("- insert:\n    - id: x\n      name: '@dsh/x'\n      disabled: 'yes'")]
    public void Parse_RejectsExpressionsInMetadataAndNonBoolDisabled(string yaml)
    {
        Assert.Throws<FormatException>(() => YamlPatchParser.Parse(yaml, "bad"));
    }

    [Fact]
    public void Parse_MalformedYamlSyntax_ThrowsFormatException()
    {
        Assert.Throws<FormatException>(() => YamlPatchParser.Parse("- insert:\n  [unclosed", "bad.yml"));
    }
}
