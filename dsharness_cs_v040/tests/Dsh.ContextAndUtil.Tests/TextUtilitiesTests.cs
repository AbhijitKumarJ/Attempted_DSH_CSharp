using System.Text;
using Dsh.Util.Text;
using Xunit;

namespace Dsh.ContextAndUtil.Tests;

public sealed class TextUtilitiesTests
{
    [Fact]
    public void IsBinary_DetectsNulInsideSampleWindow_AndIgnoresNulPastWindow()
    {
        var clean = Encoding.UTF8.GetBytes("hello world 日本語");
        Assert.False(TextDetection.IsBinary(clean));

        var withNul = new byte[100];
        withNul[50] = 0;
        Assert.True(TextDetection.IsBinary(withNul));

        var nulPastDefault = new byte[TextDetection.BinaryProbeBytes + 10];
        Array.Fill(nulPastDefault, (byte)'a');
        nulPastDefault[TextDetection.BinaryProbeBytes + 5] = 0;
        Assert.False(TextDetection.IsBinary(nulPastDefault));
    }

    [Fact]
    public void TryDecodeUtf8Strict_RejectsInvalidUtf8AndNul_AndStripsBom()
    {
        Assert.Null(TextDetection.TryDecodeUtf8Strict([0x80]));
        Assert.Null(TextDetection.TryDecodeUtf8Strict([0x61, 0x00, 0x62]));

        var nulPastSample = new byte[TextDetection.BinaryProbeBytes + 10];
        Array.Fill(nulPastSample, (byte)'a');
        nulPastSample[TextDetection.BinaryProbeBytes + 5] = 0;
        Assert.Null(TextDetection.TryDecodeUtf8Strict(nulPastSample));

        var bomUtf8 = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("ok 你好")).ToArray();
        Assert.Equal("ok 你好", TextDetection.TryDecodeUtf8Strict(bomUtf8));
    }

    [Fact]
    public void FindAndRedactSecrets_DetectsPublishedFormats_LeavesOrdinaryTextUntouched()
    {
        var plain = "service=payment model=sk-no-digits-here-at-all-xyz";
        Assert.Empty(TextSecrets.FindSecrets(plain));
        Assert.Equal(plain, TextSecrets.RedactSecrets(plain));

        var skKey = "sk-1234567890abcdefghijklmnop";
        var ghKey = "ghp_" + new string('a', 36);
        var awsId = "AKIA1234567890ABCDEF";
        var input = $"k1={skKey} k2={ghKey} k3={awsId}";
        var matches = TextSecrets.FindSecrets(input);
        Assert.Equal(3, matches.Count);
        Assert.Equal(skKey, matches[0].Value);
        Assert.Equal(ghKey, matches[1].Value);
        Assert.Equal(awsId, matches[2].Value);

        var redacted = TextSecrets.RedactSecrets(input);
        Assert.DoesNotContain(skKey, redacted);
        Assert.DoesNotContain(ghKey, redacted);
        Assert.DoesNotContain(awsId, redacted);
        Assert.Equal("k1=[REDACTED] k2=[REDACTED] k3=[REDACTED]", redacted);
    }

    [Fact]
    public void FindSecrets_DetectsPrivateKeyBlockAndUrlPassword()
    {
        var pem = "before -----BEGIN RSA PRIVATE KEY-----\nMIIE\n-----END RSA PRIVATE KEY----- after";
        var pemMatches = TextSecrets.FindSecrets(pem);
        Assert.Single(pemMatches);
        Assert.Equal("private-key", pemMatches[0].Kind);
        Assert.Contains("BEGIN RSA PRIVATE KEY", pemMatches[0].Value);

        var url = "https://alice:s3cr3tPass@example.com/path";
        var urlMatches = TextSecrets.FindSecrets(url);
        Assert.Single(urlMatches);
        Assert.Equal("address-password", urlMatches[0].Kind);
        Assert.Equal("s3cr3tPass", urlMatches[0].Value);
    }

    [Fact]
    public void FilterFuzzy_RanksExactPrefixOverSubstringOverSubsequence_AndSupportsCjk()
    {
        var items = new[] { "my_session_helper", "session_list", "sub_session", "s_e_s_s_i_o_n", "会话管理" };
        Assert.Equal(items, TextSearch.FilterFuzzy(items, "   ", x => x));

        var ranked = TextSearch.FilterFuzzy(items, "session", x => x);
        Assert.Equal("session_list", ranked[0]);
        Assert.Contains("sub_session", ranked);
        Assert.Contains("my_session_helper", ranked);
        Assert.DoesNotContain("会话管理", ranked);

        var cjk = TextSearch.FilterFuzzy(items, "会话", x => x);
        Assert.Equal(["会话管理"], cjk);
    }
}
