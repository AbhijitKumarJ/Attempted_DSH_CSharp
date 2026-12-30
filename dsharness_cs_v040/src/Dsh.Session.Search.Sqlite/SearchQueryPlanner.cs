using Dsh.Session.Search;

namespace Dsh.Session.Search.Sqlite;

internal static class SearchQueryPlanner
{
    public const int ExcerptRadius = 80;

    /// <summary>
    /// Wraps the literal query as an FTS5 phrase (doubling embedded quotes) so operators
    /// such as <c>AND</c>, <c>OR</c>, <c>NEAR</c>, <c>*</c>, and parens are treated strictly as literal text.
    /// </summary>
    public static string ToFts5Phrase(string query) =>
        "\"" + query.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    public static bool CanUseTrigramFts(string query) => query.EnumerateRunes().Count() >= 3;

    public static string EscapeLike(string query) =>
        query
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    public static (string Excerpt, IReadOnlyList<MatchSpan> Highlights) BuildExcerpt(string body, string query)
    {
        var idx = body.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
        {
            var fallback = body.Length > ExcerptRadius * 2 ? body[..(ExcerptRadius * 2)] : body;
            return (fallback, []);
        }

        var start = Math.Max(0, idx - ExcerptRadius);
        var end = Math.Min(body.Length, idx + query.Length + ExcerptRadius);
        var excerpt = body[start..end];
        var relStart = idx - start;
        return (excerpt, [new MatchSpan(relStart, query.Length)]);
    }
}
