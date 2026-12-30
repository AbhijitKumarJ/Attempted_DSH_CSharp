using System.Text.Json;
using Dsh.Llm.Core;

namespace Dsh.Llm.Generic;

internal static class GenericAdapterHelpers
{
    public const string UserAgent = "dsh-dotnet/0.1.0";

    public static bool TryReadInt32(JsonElement obj, string propertyName, out int value)
    {
        if (obj.ValueKind == JsonValueKind.Object
            && obj.TryGetProperty(propertyName, out var el)
            && el.ValueKind == JsonValueKind.Number
            && el.TryGetInt32(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    public static string BuildEndpoint(string baseUrl, string suffixPath)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(trimmed))
            throw new LlmException(new LlmFailure(
                LlmFailureCodes.InvalidRequest,
                $"Explicit baseUrl is required for generic provider endpoint '{suffixPath}'."));

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme is not ("http" or "https")))
        {
            throw new LlmException(new LlmFailure(
                LlmFailureCodes.InvalidRequest,
                $"Invalid baseUrl '{baseUrl}': expected an absolute http:// or https:// URL."));
        }

        var normalizedSuffix = suffixPath.StartsWith('/') ? suffixPath : "/" + suffixPath;
        if (normalizedSuffix.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase)
            && trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + normalizedSuffix[3..];
        }

        return trimmed + normalizedSuffix;
    }

    public static string ClassifyProviderError(string body, int? statusCode)
    {
        if (statusCode is 401 or 403) return LlmFailureCodes.Auth;
        if (statusCode == 429) return LlmFailureCodes.RateLimit;
        if (statusCode >= 500) return LlmFailureCodes.Server;

        var lower = body.ToLowerInvariant();
        if (lower.Contains("context_length_exceeded", StringComparison.Ordinal)
            || lower.Contains("context window", StringComparison.Ordinal)
            || lower.Contains("maximum context length", StringComparison.Ordinal)
            || lower.Contains("too many tokens", StringComparison.Ordinal)
            || lower.Contains("prompt is too long", StringComparison.Ordinal))
        {
            return LlmFailureCodes.ContextWindowExceeded;
        }
        if (lower.Contains("insufficient_quota", StringComparison.Ordinal)
            || lower.Contains("quota exceeded", StringComparison.Ordinal))
        {
            return LlmFailureCodes.Quota;
        }
        if (lower.Contains("rate limit", StringComparison.Ordinal)
            || lower.Contains("rate_limit", StringComparison.Ordinal)
            || lower.Contains("overloaded", StringComparison.Ordinal))
        {
            return LlmFailureCodes.RateLimit;
        }
        if (lower.Contains("invalid_api_key", StringComparison.Ordinal)
            || lower.Contains("unauthorized", StringComparison.Ordinal)
            || lower.Contains("authentication", StringComparison.Ordinal))
        {
            return LlmFailureCodes.Auth;
        }

        return statusCode is >= 400 and < 500
            ? LlmFailureCodes.InvalidRequest
            : LlmFailureCodes.Server;
    }

    public static string? ReadNonEmptyString(IReadOnlyDictionary<string, object?>? map, string key)
    {
        if (map is null || !map.TryGetValue(key, out var raw) || raw is not string s)
            return null;
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public static int? ReadInt(IReadOnlyDictionary<string, object?>? map, string key)
    {
        if (map is null || !map.TryGetValue(key, out var raw) || raw is null)
            return null;
        return raw switch
        {
            int i => i,
            long l when l is >= int.MinValue and <= int.MaxValue => (int)l,
            double d when d is >= int.MinValue and <= int.MaxValue => (int)d,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => null
        };
    }

    public static bool? ReadBool(IReadOnlyDictionary<string, object?>? map, string key)
    {
        if (map is null || !map.TryGetValue(key, out var raw) || raw is null)
            return null;
        return raw switch
        {
            bool b => b,
            string s when bool.TryParse(s, out var parsed) => parsed,
            _ => null
        };
    }

    public static IReadOnlyDictionary<string, string>? ReadHeaders(IReadOnlyDictionary<string, object?>? map, string key)
    {
        if (map is null || !map.TryGetValue(key, out var raw) || raw is not IReadOnlyDictionary<string, object?> dict)
            return null;

        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (k, v) in dict)
        {
            if (!string.IsNullOrWhiteSpace(k) && v is string sv)
                result[k.Trim()] = sv;
        }
        return result.Count == 0 ? null : result;
    }
}
