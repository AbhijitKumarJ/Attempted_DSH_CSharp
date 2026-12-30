using System.Text;
using System.Text.RegularExpressions;
using Dsh.Subagent.Core;

namespace Dsh.Subagent.External;

public static partial class DiagnosticSanitizer
{
    [GeneratedRegex(@"(?i)(sk-[A-Za-z0-9_-]{8,}|Bearer\s+[A-Za-z0-9._-]+|(?:api[_-]?key|token|secret|password)\s*[=:]\s*\S+)")]
    private static partial Regex SecretPattern();

    public static string? Sanitize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var redacted = SecretPattern().Replace(text.Trim(), "[REDACTED]");
        var bytes = Encoding.UTF8.GetBytes(redacted);
        if (bytes.Length <= SubagentConstants.MaxDiagnosticBytes) return redacted;

        // Avoid splitting a multi-byte UTF-8 sequence at the boundary.
        var len = SubagentConstants.MaxDiagnosticBytes;
        while (len > 0 && (bytes[len - 1] & 0b1100_0000) == 0b1000_0000) len--;
        if (len > 0 && (bytes[len - 1] & 0b1000_0000) != 0) len--;
        return Encoding.UTF8.GetString(bytes, 0, len);
    }
}
