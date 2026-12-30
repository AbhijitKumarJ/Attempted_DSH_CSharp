using System.Globalization;
using System.Text;

namespace Dsh.Util.Text;

/// <summary>
/// Multilingual fuzzy filtering for in-memory lists.
/// Ported from <c>@deepseek-ai/dsh-util-text-search</c> (prefix &gt; substring &gt; word-start subsequence; ties preserve input order).
/// </summary>
public static class TextSearch
{
    private const double FuzzyPrefix = 4.0;
    private const double FuzzySubstring = 3.0;
    private const double FuzzySubsequence = 2.0;
    private const double SecondarySubstring = 1.0;

    public static string FoldText(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return Strip(value).ToLowerInvariant();
    }

    public static IReadOnlyList<T> FilterFuzzy<T>(
        IEnumerable<T> items,
        string query,
        Func<T, string> selector)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(selector);

        var list = items as IReadOnlyList<T> ?? items.ToList();
        var terms = SplitTerms(query);
        if (terms.Length == 0)
            return list;

        var ranked = new List<(int Index, double Score)>();
        for (var i = 0; i < list.Count; i++)
        {
            var raw = selector(list[i]);
            if (string.IsNullOrEmpty(raw))
                continue;

            var stripped = Strip(raw);
            var folded = stripped.ToLowerInvariant();
            double total = 0;
            var allMatched = true;
            foreach (var term in terms)
            {
                var hit = ScoreTerm(term, stripped, folded);
                if (hit is null)
                {
                    allMatched = false;
                    break;
                }
                total += hit.Value;
            }

            if (allMatched)
                ranked.Add((i, total));
        }

        ranked.Sort(static (a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var result = new T[ranked.Count];
        for (var i = 0; i < ranked.Count; i++)
            result[i] = list[ranked[i].Index];
        return result;
    }

    public static IReadOnlyList<T> FilterFuzzy<T>(
        IEnumerable<T> items,
        string query,
        Func<T, IEnumerable<string?>> fuzzyKeys,
        Func<T, IEnumerable<string?>>? substringKeys = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(fuzzyKeys);

        var list = items as IReadOnlyList<T> ?? items.ToList();
        var terms = SplitTerms(query);
        if (terms.Length == 0)
            return list;

        var ranked = new List<(int Index, double Score)>();
        for (var i = 0; i < list.Count; i++)
        {
            var item = list[i];
            var fKeys = fuzzyKeys(item)
                .Where(static k => !string.IsNullOrEmpty(k))
                .Select(static k =>
                {
                    var s = Strip(k!);
                    return (Stripped: s, Folded: s.ToLowerInvariant());
                })
                .ToList();
            var sKeys = substringKeys is null
                ? []
                : substringKeys(item)
                    .Where(static k => !string.IsNullOrEmpty(k))
                    .Select(static k => FoldText(k!))
                    .ToList();

            double total = 0;
            var allMatched = true;
            foreach (var term in terms)
            {
                double? best = null;
                foreach (var (s, f) in fKeys)
                {
                    var score = ScoreTerm(term, s, f);
                    if (score is not null && (best is null || score.Value > best.Value))
                        best = score;
                }
                foreach (var s in sKeys)
                {
                    if (s.Contains(term, StringComparison.Ordinal) && (best is null || SecondarySubstring > best.Value))
                        best = SecondarySubstring;
                }
                if (best is null)
                {
                    allMatched = false;
                    break;
                }
                total += best.Value;
            }

            if (allMatched)
                ranked.Add((i, total));
        }

        ranked.Sort(static (a, b) =>
        {
            var cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Index.CompareTo(b.Index);
        });

        var result = new T[ranked.Count];
        for (var i = 0; i < ranked.Count; i++)
            result[i] = list[ranked[i].Index];
        return result;
    }

    private static string[] SplitTerms(string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(FoldText)
            .Where(static t => t.Length > 0)
            .ToArray();

    private static double? ScoreTerm(string term, string stripped, string folded)
    {
        var idx = folded.IndexOf(term, StringComparison.Ordinal);
        if (idx == 0)
            return FuzzyPrefix;
        if (idx > 0)
            return FuzzySubstring;

        var subScore = ScoreWordStartSubsequence(term, stripped, folded);
        return subScore is null ? null : FuzzySubsequence + Math.Min(subScore.Value, 0.99);
    }

    private static double? ScoreWordStartSubsequence(string term, string stripped, string folded)
    {
        var ti = 0;
        var matchedWordStarts = 0;
        var lastMatch = -1;
        var firstMatch = -1;

        for (var i = 0; i < folded.Length && ti < term.Length; i++)
        {
            if (folded[i] != term[ti])
                continue;

            var isStart = IsWordStart(stripped, i);
            if (ti == 0 && !isStart)
                continue;

            if (firstMatch < 0)
                firstMatch = i;
            if (isStart)
                matchedWordStarts++;
            lastMatch = i;
            ti++;
        }

        if (ti < term.Length || firstMatch < 0)
            return null;

        var span = Math.Max(1, lastMatch - firstMatch + 1);
        var compactness = (double)term.Length / span;
        var startBonus = (double)matchedWordStarts / term.Length;
        return Math.Clamp(0.5 * compactness + 0.5 * startBonus, 0.0, 0.99);
    }

    private static bool IsWordStart(string text, int index)
    {
        if (index == 0)
            return true;
        var ch = text[index];
        var prev = text[index - 1];
        if (!char.IsLetterOrDigit(prev))
            return true;
        if (IsUnspacedScript(ch))
            return true;
        return char.IsUpper(ch) && char.IsLower(prev);
    }

    private static bool IsUnspacedScript(char ch) =>
        ch is (>= '\u4E00' and <= '\u9FFF')
            or (>= '\u3400' and <= '\u4DBF')
            or (>= '\u3040' and <= '\u309F')
            or (>= '\u30A0' and <= '\u30FF')
            or (>= '\uAC00' and <= '\uD7AF');

    private static string Strip(string value)
    {
        var isPrintableAscii = true;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c < 0x20 || c > 0x7E)
            {
                isPrintableAscii = false;
                break;
            }
        }
        if (isPrintableAscii)
            return value;

        var decomposed = value.Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (ch is >= '\u0300' and <= '\u036F')
                continue;
            sb.Append(MapStroked(ch));
        }
        return sb.ToString().Normalize(NormalizationForm.FormKC);
    }

    private static char MapStroked(char ch) => ch switch
    {
        'ø' => 'o', 'Ø' => 'O',
        'ł' => 'l', 'Ł' => 'L',
        'đ' => 'd', 'Đ' => 'D',
        'ð' => 'd', 'Ð' => 'D',
        'ı' => 'i',
        'ħ' => 'h', 'Ħ' => 'H',
        'ŧ' => 't', 'Ŧ' => 'T',
        _ => ch,
    };
}
