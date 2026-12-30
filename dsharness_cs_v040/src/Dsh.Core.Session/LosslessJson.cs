using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Dsh.Llm.Core;

namespace Dsh.Core.Session;

public sealed record EmptyJsonObject
{
    public static readonly EmptyJsonObject Instance = new();
}

public static class LosslessJson
{
    private static readonly Lock _lock = new();
    private static ImmutableArray<IJsonTypeInfoResolver> _resolvers = [LlmJsonContext.Default, SessionJsonContext.Default];
    private static volatile JsonSerializerOptions _cachedOptions = BuildOptions(_resolvers);

    public static JsonSerializerOptions Options => _cachedOptions;

    public static void RegisterResolver(IJsonTypeInfoResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);

        lock (_lock)
        {
            if (_resolvers.Contains(resolver))
                return;

            _resolvers = _resolvers.Add(resolver);
            _cachedOptions = BuildOptions(_resolvers);
        }
    }

    public static JsonTypeInfo<T> GetRequiredTypeInfo<T>()
    {
        var options = Options;
        return options.TryGetTypeInfo(typeof(T), out var info) && info is JsonTypeInfo<T> typed
            ? typed
            : throw new InvalidOperationException(
                $"Type '{typeof(T).FullName}' is not registered with LosslessJson. " +
                "Ensure its assembly's JsonSerializerContext is registered via LosslessJson.RegisterResolver.");
    }

    public static JsonElement Snapshot(object data, string context)
    {
        if (data is null)
            throw new ArgumentNullException(nameof(data), $"{context}: event data cannot be null.");

        try
        {
            if (data is JsonElement je)
            {
                if (je.ValueKind == JsonValueKind.Undefined)
                    throw new InvalidOperationException($"{context}: JsonElement cannot be Undefined.");

                // Round-trip validation guarantees lossless UTF-8 JSON and a detached clone.
                using var doc = JsonDocument.Parse(je.GetRawText());
                return doc.RootElement.Clone();
            }

            var typeInfo = Options.GetTypeInfo(ResolveSerializationType(data.GetType()));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data, typeInfo);
            using var parsed = JsonDocument.Parse(bytes);
            return parsed.RootElement.Clone();
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            throw new InvalidOperationException($"{context}: payload is not losslessly JSON-serializable: {ex.Message}", ex);
        }
    }

    public static JsonElement Snapshot<T>(T data, string context)
    {
        if (data is null)
            throw new ArgumentNullException(nameof(data), $"{context}: event data cannot be null.");

        return Snapshot((object)data, context);
    }

    public static T Deserialize<T>(JsonElement element) =>
        element.Deserialize(GetRequiredTypeInfo<T>())
        ?? throw new InvalidOperationException($"Failed to deserialize {typeof(T).Name} from session event payload.");

    public static T? Deserialize<T>(ReadOnlySpan<byte> utf8Json) =>
        JsonSerializer.Deserialize(utf8Json, GetRequiredTypeInfo<T>());

    public static T? Deserialize<T>(string json) =>
        JsonSerializer.Deserialize(json, GetRequiredTypeInfo<T>());

    public static byte[] SerializeToUtf8Bytes<T>(T value) =>
        JsonSerializer.SerializeToUtf8Bytes(value, GetRequiredTypeInfo<T>());

    public static void Serialize<T>(Stream utf8Json, T value) =>
        JsonSerializer.Serialize(utf8Json, value, GetRequiredTypeInfo<T>());

    public static JsonElement SerializeToElement<T>(T value) =>
        JsonSerializer.SerializeToElement(value, GetRequiredTypeInfo<T>());

    private static JsonSerializerOptions BuildOptions(ImmutableArray<IJsonTypeInfoResolver> resolvers)
    {
        var opts = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NumberHandling = JsonNumberHandling.Strict, // Rejects NaN / Infinity
            TypeInfoResolver = JsonTypeInfoResolver.Combine([.. resolvers])
        };
        opts.MakeReadOnly();
        return opts;
    }

    private static Type ResolveSerializationType(Type runtimeType)
    {
        for (var current = runtimeType; current is not null && current != typeof(object); current = current.BaseType)
        {
            if (Attribute.IsDefined(current, typeof(JsonPolymorphicAttribute), inherit: false))
                return current;
        }

        return runtimeType;
    }
}
