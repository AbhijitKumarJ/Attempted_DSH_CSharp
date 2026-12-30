using System.Globalization;
using System.Runtime.InteropServices;

namespace Cordis.Net.Loader;

public interface IExpressionServiceReader
{
    object? ReadProperty(string propertyName);
}

public sealed record ExpressionEvalContext(
    string DshHome,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    Func<string, object?> ResolveService)
{
    public string Platform =>
        OperatingSystem.IsWindows() ? "win32" :
        OperatingSystem.IsMacOS() ? "darwin" :
        OperatingSystem.IsLinux() ? "linux" :
        RuntimeInformation.OSDescription.ToLowerInvariant();
}

public static class ExpressionEvaluator
{
    public static object? EvaluateValue(ConfigValue? value, ExpressionEvalContext evalCtx) => value switch
    {
        null or ConfigNull => null,
        ConfigBool b => b.Value,
        ConfigNumber n => n.Value,
        ConfigString s => s.Value,
        ConfigList l => l.Items.Select(i => EvaluateValue(i, evalCtx)).ToList(),
        ConfigMap m => m.Entries.ToDictionary(kv => kv.Key, kv => EvaluateValue(kv.Value, evalCtx), StringComparer.Ordinal),
        ConfigExpression expr => EvaluateExpression(expr, evalCtx),
        _ => null
    };

    public static bool EvaluateDisabled(ConfigValue? disabled, ExpressionEvalContext evalCtx)
    {
        if (disabled is null or ConfigNull) return false;
        var resolved = EvaluateValue(disabled, evalCtx);
        return resolved switch
        {
            null => false,
            bool b => b,
            _ => throw new InvalidOperationException($"'disabled' expression evaluated to non-boolean value: {resolved}")
        };
    }

    public static object? EvaluateExpression(ConfigExpression expr, ExpressionEvalContext evalCtx)
    {
        var raw = expr.Expression.Trim();

        return expr.Tag switch
        {
            "!env" => EvalWithFallback(raw, key => evalCtx.Environment.TryGetValue(key, out var v) ? v : null),
            "!path" => Path.Combine(evalCtx.DshHome, raw),
            "!cwd" => evalCtx.WorkingDirectory,
            "!platform" => EvalPlatformPredicate(raw, evalCtx.Platform),
            "!ctx" => EvalWithFallback(raw, path => ReadContextPath(path, evalCtx)),
            "!expr" or "!!js" => EvalMiniExpr(raw, evalCtx),
            _ => throw new NotSupportedException($"Unsupported expression tag: {expr.Tag}")
        };
    }

    private static object? EvalMiniExpr(string raw, ExpressionEvalContext evalCtx)
    {
        var splitIdx = FindTopLevelOperator(raw, "??");
        var isNullish = splitIdx >= 0;
        if (!isNullish) splitIdx = FindTopLevelOperator(raw, "||");

        if (splitIdx >= 0)
        {
            var lhs = EvalMiniExpr(raw[..splitIdx].Trim(), evalCtx);
            var hasValue = isNullish ? lhs is not null : lhs is not null and not "" and not false;
            return hasValue ? lhs : EvalMiniExpr(raw[(splitIdx + 2)..].Trim(), evalCtx);
        }

        var eqIdx = FindTopLevelOperator(raw, "===");
        if (eqIdx >= 0)
        {
            var left = EvalAtom(raw[..eqIdx].Trim(), evalCtx);
            var right = EvalAtom(raw[(eqIdx + 3)..].Trim(), evalCtx);
            return AreValuesEqual(left, right);
        }

        var neqIdx = FindTopLevelOperator(raw, "!==");
        if (neqIdx >= 0)
        {
            var left = EvalAtom(raw[..neqIdx].Trim(), evalCtx);
            var right = EvalAtom(raw[(neqIdx + 3)..].Trim(), evalCtx);
            return !AreValuesEqual(left, right);
        }

        return EvalAtom(raw, evalCtx);
    }

    private static int FindTopLevelOperator(string raw, string op)
    {
        var depth = 0;
        char quote = '\0';
        for (var i = 0; i <= raw.Length - op.Length; i++)
        {
            var ch = raw[i];
            if (quote != '\0')
            {
                if (ch == quote) quote = '\0';
                continue;
            }

            if (ch is '\'' or '"')
            {
                quote = ch;
                continue;
            }

            if (ch == '(') depth++;
            else if (ch == ')' && depth > 0) depth--;
            else if (depth == 0 && raw.AsSpan(i).StartsWith(op, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private static object? EvalAtom(string atom, ExpressionEvalContext evalCtx)
    {
        if (atom == "process.cwd()") return evalCtx.WorkingDirectory;
        if (atom == "process.platform") return evalCtx.Platform;
        if (atom.StartsWith("process.env.", StringComparison.Ordinal))
        {
            var envKey = atom["process.env.".Length..];
            return evalCtx.Environment.TryGetValue(envKey, out var v) ? v : null;
        }
        if (atom.StartsWith("ctx.", StringComparison.Ordinal))
            return ReadContextPath(atom["ctx.".Length..], evalCtx);

        if (atom.StartsWith("Number(", StringComparison.Ordinal) && atom.EndsWith(')'))
        {
            var inner = EvalMiniExpr(atom["Number(".Length..^1].Trim(), evalCtx);
            return inner is null ? null : Convert.ToDouble(inner, CultureInfo.InvariantCulture);
        }

        if (atom.StartsWith("dshHomePath(", StringComparison.Ordinal) && atom.EndsWith(')'))
        {
            var innerRaw = atom["dshHomePath(".Length..^1].Trim();
            if (string.IsNullOrEmpty(innerRaw))
                return evalCtx.DshHome;
            var inner = EvalMiniExpr(innerRaw, evalCtx);
            var sub = inner?.ToString() ?? string.Empty;
            var normalized = sub
                .TrimStart('/', '\\')
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            return string.IsNullOrWhiteSpace(normalized)
                ? evalCtx.DshHome
                : Path.Combine(evalCtx.DshHome, normalized);
        }

        return ParseLiteral(atom, allowBareWord: false);
    }

    private static object? EvalWithFallback(string raw, Func<string, object?> resolver)
    {
        var idx = raw.IndexOf("??", StringComparison.Ordinal);
        if (idx < 0) return resolver(raw);

        var primary = resolver(raw[..idx].Trim());
        return primary ?? ParseLiteral(raw[(idx + 2)..].Trim(), allowBareWord: true);
    }

    private static bool EvalPlatformPredicate(string raw, string current)
    {
        if (raw.StartsWith('!')) return !string.Equals(current, raw[1..].Trim(), StringComparison.OrdinalIgnoreCase);
        return string.Equals(current, raw, StringComparison.OrdinalIgnoreCase);
    }

    private static object? ReadContextPath(string path, ExpressionEvalContext evalCtx)
    {
        var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;

        var current = evalCtx.ResolveService(parts[0]);
        for (var i = 1; i < parts.Length && current is not null; i++)
        {
            var prop = parts[i];
            current = current switch
            {
                IExpressionServiceReader reader => reader.ReadProperty(prop),
                IReadOnlyDictionary<string, object?> dict => dict.TryGetValue(prop, out var val) ? val : null,
                _ => throw new NotSupportedException(
                    $"Service '{parts[0]}' ({current.GetType().Name}) must implement {nameof(IExpressionServiceReader)} to expose '.{prop}' in NativeAOT mode.")
            };
        }
        return current;
    }

    private static bool AreValuesEqual(object? left, object? right)
    {
        if (IsNumeric(left) && IsNumeric(right))
            return Convert.ToDouble(left, CultureInfo.InvariantCulture) == Convert.ToDouble(right, CultureInfo.InvariantCulture);
        return Equals(left, right);
    }

    private static bool IsNumeric(object? value) =>
        value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static object? ParseLiteral(string token, bool allowBareWord)
    {
        if (token is "null" or "undefined") return null;
        if (bool.TryParse(token, out var b)) return b;
        if (token.Length >= 2 && ((token.StartsWith('\'') && token.EndsWith('\'')) || (token.StartsWith('"') && token.EndsWith('"'))))
            return token[1..^1];
        if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n))
            return n;
        if (allowBareWord)
            return token;
        throw new NotSupportedException($"Unsupported expression token: '{token}'.");
    }
}
