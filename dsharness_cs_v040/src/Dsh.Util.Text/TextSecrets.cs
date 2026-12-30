using System.Text;

namespace Dsh.Util.Text;

public sealed record SecretMatch(string Kind, int Start, int End, string Value);

/// <summary>
/// Linear, format-validated credential scanner ported from <c>@deepseek-ai/dsh-util-text-secrets</c>.
/// </summary>
public static class TextSecrets
{
    private const ushort KeyClass = 1;
    private const ushort AlnumClass = 2;
    private const ushort WordClass = 4;
    private const ushort AlnumDashClass = 8;
    private const ushort UpperAlnumClass = 16;
    private const ushort LabelClass = 32;
    private const ushort SchemeClass = 64;
    private const ushort LowerClass = 128;
    private const ushort UserClass = 256;
    private const ushort PasswordClass = 512;

    private const int KindKeyBlock = 0;
    private const int KindAddress = 1;
    private const int KindPrefixed = 2;

    private const int ShapeRun = 0;
    private const int ShapeBounded = 1;
    private const int ShapeSk = 2;
    private const int ShapeGoogle = 3;
    private const int ShapeJwt = 4;

    private readonly record struct CredentialFormat(
        string Literal,
        int Kind,
        int Shape,
        ushort RunClass,
        int Min,
        int Max = 0);

    private static readonly ushort[] CharClasses = BuildCharClasses();

    private static readonly CredentialFormat[] Formats =
    [
        new("-----BEGIN ", KindKeyBlock, ShapeRun, 0, 0),
        new("://", KindAddress, ShapeRun, 0, 0),
        new("sk-", KindPrefixed, ShapeSk, KeyClass, 20),
        new("AIza", KindPrefixed, ShapeGoogle, KeyClass, 35),
        new("ghp_", KindPrefixed, ShapeRun, AlnumClass, 36),
        new("gho_", KindPrefixed, ShapeRun, AlnumClass, 36),
        new("ghu_", KindPrefixed, ShapeRun, AlnumClass, 36),
        new("ghs_", KindPrefixed, ShapeRun, AlnumClass, 36),
        new("ghr_", KindPrefixed, ShapeRun, AlnumClass, 36),
        new("github_pat_", KindPrefixed, ShapeRun, WordClass, 22),
        new("glpat-", KindPrefixed, ShapeRun, KeyClass, 20),
        new("npm_", KindPrefixed, ShapeRun, AlnumClass, 36),
        new("hf_", KindPrefixed, ShapeRun, AlnumClass, 30),
        new("AKIA", KindPrefixed, ShapeBounded, UpperAlnumClass, 16, 16),
        new("ASIA", KindPrefixed, ShapeBounded, UpperAlnumClass, 16, 16),
        new("LTAI", KindPrefixed, ShapeBounded, AlnumClass, 12, 20),
        new("AKID", KindPrefixed, ShapeBounded, AlnumClass, 28, 36),
        new("xoxa-", KindPrefixed, ShapeRun, AlnumDashClass, 10),
        new("xoxb-", KindPrefixed, ShapeRun, AlnumDashClass, 10),
        new("xoxp-", KindPrefixed, ShapeRun, AlnumDashClass, 10),
        new("xoxr-", KindPrefixed, ShapeRun, AlnumDashClass, 10),
        new("xoxs-", KindPrefixed, ShapeRun, AlnumDashClass, 10),
        new("sk_live_", KindPrefixed, ShapeRun, AlnumClass, 16),
        new("sk_test_", KindPrefixed, ShapeRun, AlnumClass, 16),
        new("rk_live_", KindPrefixed, ShapeRun, AlnumClass, 16),
        new("rk_test_", KindPrefixed, ShapeRun, AlnumClass, 16),
        new("whsec_", KindPrefixed, ShapeRun, AlnumClass, 24),
        new("eyJ", KindPrefixed, ShapeJwt, KeyClass, 8, 2048),
    ];

    public static IReadOnlyList<SecretMatch> FindSecrets(string input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var results = new List<SecretMatch>();
        var cursor = 0;

        while (cursor < input.Length)
        {
            if (!TryFindNext(input, cursor, out var start, out var end, out var kind))
                break;

            results.Add(new SecretMatch(kind, start, end, input[start..end]));
            cursor = Math.Max(end, start + 1);
        }

        return results;
    }

    public static string RedactSecrets(string input, string replacement = "[REDACTED]")
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(replacement);

        var matches = FindSecrets(input);
        if (matches.Count == 0)
            return input;

        var sb = new StringBuilder(input.Length);
        var cursor = 0;
        foreach (var match in matches)
        {
            sb.Append(input, cursor, match.Start - cursor);
            sb.Append(replacement);
            cursor = match.End;
        }
        sb.Append(input, cursor, input.Length - cursor);
        return sb.ToString();
    }

    private static bool TryFindNext(string text, int from, out int matchStart, out int matchEnd, out string matchKind)
    {
        matchStart = -1;
        matchEnd = -1;
        matchKind = "prefixed-key";

        var bestStart = -1;
        var bestEnd = -1;
        var bestKind = KindPrefixed;

        for (var i = from; i < text.Length; i++)
        {
            if (bestStart >= 0 && (i >= bestEnd || bestEnd == text.Length))
                break;

            var ch = text[i];
            if (ch >= 128)
                continue;

            for (var f = 0; f < Formats.Length; f++)
            {
                ref readonly var fmt = ref Formats[f];
                if (fmt.Literal[0] != ch)
                    continue;
                if (!StartsWithOrdinal(text, i, fmt.Literal))
                    continue;

                if (fmt.Kind == KindAddress)
                {
                    if (TryMatchAddressPassword(text, i, out var pwStart, out var pwEnd) && pwStart >= from)
                        MergeCandidate(ref bestStart, ref bestEnd, ref bestKind, pwStart, pwEnd, KindAddress);
                    continue;
                }

                var candidateEnd = fmt.Kind == KindKeyBlock
                    ? MatchKeyBlockEnd(text, i)
                    : MatchPrefixedEnd(text, i, fmt);

                if (candidateEnd >= 0)
                    MergeCandidate(ref bestStart, ref bestEnd, ref bestKind, i, candidateEnd, fmt.Kind);
            }
        }

        if (bestStart < 0)
            return false;

        matchStart = bestStart;
        matchEnd = bestEnd;
        matchKind = bestKind switch
        {
            KindKeyBlock => "private-key",
            KindAddress => "address-password",
            _ => "prefixed-key",
        };
        return true;
    }

    private static void MergeCandidate(
        ref int bestStart,
        ref int bestEnd,
        ref int bestKind,
        int start,
        int end,
        int kind)
    {
        if (bestStart < 0 || start < bestStart)
        {
            bestStart = start;
            bestEnd = end;
            bestKind = kind;
            return;
        }

        if (start == bestStart)
        {
            if (kind < bestKind)
                bestKind = kind;
            if (end > bestEnd)
                bestEnd = end;
            return;
        }

        if (start < bestEnd && end > bestEnd)
        {
            bestEnd = end;
            if (kind < bestKind)
                bestKind = kind;
        }
    }

    private static int MatchKeyBlockEnd(string text, int at)
    {
        var headerEnd = MatchLabelEnd(text, at + "-----BEGIN ".Length);
        if (headerEnd < 0)
            return -1;

        var pos = headerEnd;
        while (pos < text.Length)
        {
            var idx = text.IndexOf("-----END ", pos, StringComparison.Ordinal);
            if (idx < 0)
                return text.Length;
            var end = MatchLabelEnd(text, idx + "-----END ".Length);
            if (end >= 0)
                return end;
            pos = idx + 1;
        }

        return text.Length;
    }

    private static int MatchLabelEnd(string text, int start)
    {
        var limit = Math.Min(text.Length, start + 52);
        var idx = start;
        while (idx < limit)
        {
            var c = text[idx];
            if (c >= 128 || (CharClasses[c] & LabelClass) == 0)
                break;
            idx++;
        }

        const string suffix = "PRIVATE KEY-----";
        var tail = idx - "PRIVATE KEY".Length;
        return idx < start + 52 && tail >= start && StartsWithOrdinal(text, tail, suffix)
            ? tail + suffix.Length
            : -1;
    }

    private static bool TryMatchAddressPassword(string text, int at, out int pwStart, out int pwEnd)
    {
        pwStart = -1;
        pwEnd = -1;
        if (!HasSchemeBefore(text, at))
            return false;

        var userStart = at + 3;
        var userEnd = ScanClass(text, userStart, UserClass, allowWideNonSpace: true, maxLength: 257);
        if (userEnd - userStart > 256 || userEnd >= text.Length || text[userEnd] != ':')
            return false;

        var start = userEnd + 1;
        var end = ScanClass(text, start, PasswordClass, allowWideNonSpace: true);
        if (end == start || end >= text.Length || text[end] != '@')
            return false;

        pwStart = start;
        pwEnd = end;
        return true;
    }

    private static bool HasSchemeBefore(string text, int at)
    {
        for (var start = at - 1; start >= 0 && start >= at - 16; start--)
        {
            var c = text[start];
            var bits = c < 128 ? CharClasses[c] : (ushort)0;
            if ((bits & SchemeClass) == 0)
                return false;
            if ((bits & LowerClass) != 0 && at - start >= 2 && !IsWordAt(text, start - 1))
                return true;
        }
        return false;
    }

    private static int MatchPrefixedEnd(string text, int at, in CredentialFormat fmt)
    {
        if (IsWordAt(text, at - 1))
            return -1;

        var start = at + fmt.Literal.Length;
        if (fmt.Shape == ShapeSk)
        {
            var end = ScanAsciiClass(text, start, KeyClass);
            if (end - start < fmt.Min)
                return -1;
            var digitLimit = Math.Min(end, start + 256);
            for (var i = start; i < digitLimit; i++)
            {
                if (char.IsAsciiDigit(text[i]))
                    return end;
            }
            return -1;
        }

        var runEnd = ScanAsciiClass(text, start, fmt.RunClass);
        var len = runEnd - start;
        if (len < fmt.Min)
            return -1;

        return fmt.Shape switch
        {
            ShapeRun => runEnd,
            ShapeGoogle => start + fmt.Min,
            ShapeBounded => len <= fmt.Max && !IsWordAt(text, runEnd) ? runEnd : -1,
            ShapeJwt => MatchJwtRest(text, len, fmt.Max, fmt.Min, runEnd),
            _ => -1,
        };
    }

    private static int MatchJwtRest(string text, int headerLen, int maxHeader, int minPart, int end)
    {
        if (headerLen > maxHeader || !StartsWithOrdinal(text, end, ".eyJ"))
            return -1;

        var payloadStart = end + 4;
        var payloadEnd = ScanAsciiClass(text, payloadStart, KeyClass);
        if (payloadEnd - payloadStart < minPart || payloadEnd >= text.Length || text[payloadEnd] != '.')
            return -1;

        var sigStart = payloadEnd + 1;
        var sigEnd = ScanAsciiClass(text, sigStart, KeyClass);
        return sigEnd - sigStart >= minPart ? sigEnd : -1;
    }

    private static int ScanAsciiClass(string text, int start, ushort cls)
    {
        var i = start;
        while (i < text.Length)
        {
            var c = text[i];
            if (c >= 128 || (CharClasses[c] & cls) == 0)
                break;
            i++;
        }
        return i;
    }

    private static int ScanClass(string text, int start, ushort cls, bool allowWideNonSpace, int maxLength = int.MaxValue)
    {
        var limit = maxLength == int.MaxValue ? text.Length : Math.Min(text.Length, start + maxLength);
        var i = start;
        while (i < limit)
        {
            var c = text[i];
            if (c < 128)
            {
                if ((CharClasses[c] & cls) == 0)
                    break;
            }
            else if (!allowWideNonSpace || IsWideSpace(c))
            {
                break;
            }
            i++;
        }
        return i;
    }

    private static bool IsWideSpace(char c) =>
        c is '\u00A0' or '\u1680' or >= '\u2000' and <= '\u200A'
            or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000' or '\uFEFF';

    private static bool IsWordAt(string text, int index)
    {
        if ((uint)index >= (uint)text.Length)
            return false;
        var c = text[index];
        return c < 128 && (CharClasses[c] & WordClass) != 0;
    }

    private static bool StartsWithOrdinal(string text, int offset, string value)
    {
        if (offset < 0 || offset + value.Length > text.Length)
            return false;
        return string.CompareOrdinal(text, offset, value, 0, value.Length) == 0;
    }

    private static ushort[] BuildCharClasses()
    {
        var table = new ushort[128];
        for (var code = 0; code < 128; code++)
        {
            var upper = code is >= 'A' and <= 'Z';
            var lower = code is >= 'a' and <= 'z';
            var digit = code is >= '0' and <= '9';
            var alnum = upper || lower || digit;
            var authority = code is not (>= '\t' and <= '\r' or ' ' or '/' or '@' or '?' or '#');
            ushort bits = 0;
            if (alnum || code is '_' or '-') bits |= KeyClass;
            if (alnum) bits |= AlnumClass;
            if (alnum || code == '_') bits |= WordClass;
            if (alnum || code == '-') bits |= AlnumDashClass;
            if (upper || digit) bits |= UpperAlnumClass;
            if (upper || digit || code == ' ') bits |= LabelClass;
            if (lower || digit || code is '+' or '.' or '-') bits |= SchemeClass;
            if (lower) bits |= LowerClass;
            if (authority && code != ':') bits |= UserClass;
            if (authority) bits |= PasswordClass;
            table[code] = bits;
        }
        return table;
    }
}
