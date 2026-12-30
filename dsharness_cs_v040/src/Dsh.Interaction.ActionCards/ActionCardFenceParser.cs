using System.Text.RegularExpressions;

namespace Dsh.Interaction.ActionCards;

/// <summary>
/// Extracts <c>action-card</c> fenced blocks from assistant markdown text.
/// Ported from <c>@deepseek-ai/dsh-action-cards/fence</c>.
/// </summary>
public static partial class ActionCardFenceParser
{
    public const string FenceLanguage = "action-card";

    [GeneratedRegex(@"^( {0,3})((?:[-+*]|\d{1,9}[.)]) {1,4})?(`{3,}|~{3,})(.*)$")]
    private static partial Regex OpeningPattern();

    [GeneratedRegex(@"[^\w-][\s\S]*$")]
    private static partial Regex TrailingInfoPattern();

    public static IReadOnlyList<string> ExtractFences(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var found = new List<string>();
        var lines = text.Split(["\r\n", "\n"], StringSplitOptions.None);

        char markerChar = '\0';
        int markerLen = 0;
        int closingIndent = 0;
        int outdentWidth = 0;
        List<string>? content = null;
        bool inFence = false;

        foreach (var line in lines)
        {
            if (!inFence)
            {
                var match = OpeningPattern().Match(line);
                if (!match.Success)
                    continue;

                var indent = match.Groups[1].Value;
                var item = match.Groups[2].Success ? match.Groups[2].Value : null;
                var marker = match.Groups[3].Value;
                var info = match.Groups[4].Value;
                if (marker[0] == '`' && info.Contains('`'))
                    continue;

                markerChar = marker[0];
                markerLen = marker.Length;
                outdentWidth = indent.Length + (item?.Length ?? 0);
                closingIndent = (item is null ? 0 : outdentWidth) + 3;
                var lang = TrailingInfoPattern().Replace(info.Trim(), string.Empty).ToLowerInvariant();
                content = string.Equals(lang, FenceLanguage, StringComparison.Ordinal) ? [] : null;
                inFence = true;
            }
            else if (IsClosingLine(line, markerChar, markerLen, closingIndent))
            {
                if (content is not null)
                    found.Add(string.Join('\n', content));
                inFence = false;
                content = null;
            }
            else if (content is not null)
            {
                content.Add(Outdent(line, outdentWidth));
            }
        }

        if (inFence && content is not null)
            found.Add(string.Join('\n', content));

        return found;
    }

    private static bool IsClosingLine(string line, char markerChar, int minLen, int maxIndent)
    {
        var spaces = 0;
        while (spaces < line.Length && line[spaces] == ' ')
            spaces++;
        if (spaces > maxIndent)
            return false;

        var count = 0;
        while (spaces + count < line.Length && line[spaces + count] == markerChar)
            count++;
        if (count < minLen)
            return false;

        for (var i = spaces + count; i < line.Length; i++)
        {
            if (line[i] is not (' ' or '\t'))
                return false;
        }
        return true;
    }

    private static string Outdent(string line, int maxSpaces)
    {
        var i = 0;
        while (i < maxSpaces && i < line.Length && line[i] == ' ')
            i++;
        return line[i..];
    }
}
