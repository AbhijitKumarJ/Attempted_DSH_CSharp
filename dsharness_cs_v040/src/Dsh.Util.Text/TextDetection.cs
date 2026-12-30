using System.Text;

namespace Dsh.Util.Text;

/// <summary>
/// Git-rule text/binary detection and strict UTF-8 decoding.
/// Ported from <c>@deepseek-ai/dsh-util-text-detection</c>.
/// </summary>
public static class TextDetection
{
    public const int BinaryProbeBytes = 8000;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool IsBinary(ReadOnlySpan<byte> bytes, int sampleLength = BinaryProbeBytes)
    {
        if (sampleLength < 0)
            throw new ArgumentOutOfRangeException(nameof(sampleLength));

        var window = bytes.Length > sampleLength ? bytes[..sampleLength] : bytes;
        return window.IndexOf((byte)0) >= 0;
    }

    public static string? TryDecodeUtf8Strict(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IndexOf((byte)0) >= 0)
            return null;

        try
        {
            var decoded = StrictUtf8.GetString(bytes);
            if (decoded.Length > 0 && decoded[0] == '\uFEFF')
                return decoded[1..];
            return decoded;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
