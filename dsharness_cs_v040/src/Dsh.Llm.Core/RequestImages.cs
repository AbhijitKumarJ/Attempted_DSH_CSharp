namespace Dsh.Llm.Core;

/// <summary>
/// Per-occurrence request image transport budget math, ported from
/// <c>@deepseek-ai/dsh-llm/request-images</c>.
/// </summary>
public static class RequestImages
{
    public const string ImageOffloadRequiredCode = "IMAGE_OFFLOAD_REQUIRED";

    public static int Base64Length(int rawBytes) => ((rawBytes + 2) / 3) * 4;

    public static int RequiredOffloadCount(
        IReadOnlyList<int> rawLengths,
        int? maxImages,
        int? maxBytes,
        bool isBase64,
        int countQuantum = 1,
        int byteQuantum = 1)
    {
        ArgumentNullException.ThrowIfNull(rawLengths);
        if (rawLengths.Count == 0)
            return 0;

        var represented = new int[rawLengths.Count];
        long total = 0;
        for (var i = 0; i < rawLengths.Count; i++)
        {
            var len = isBase64 ? Base64Length(rawLengths[i]) : rawLengths[i];
            represented[i] = len;
            total += len;
        }

        var excessCount = maxImages is null ? 0 : Math.Max(0, represented.Length - maxImages.Value);
        var excessBytes = maxBytes is null ? 0 : Math.Max(0L, total - maxBytes.Value);
        if (excessCount == 0 && excessBytes == 0)
            return 0;

        var cq = Math.Max(1, countQuantum);
        var bq = Math.Max(1, byteQuantum);
        var removeCount = excessCount == 0 ? 0 : ((excessCount + cq - 1) / cq) * cq;
        var removeBytes = excessBytes == 0 ? 0L : ((excessBytes + bq - 1) / bq) * bq;

        var count = 0;
        long removedBytes = 0;
        foreach (var imageBytes in represented)
        {
            var byteTargetMet = removeBytes == 0
                || (bq == 1 ? removedBytes >= removeBytes : removedBytes > removeBytes);
            if (count >= removeCount && byteTargetMet)
                break;
            removedBytes += imageBytes;
            count++;
        }

        return count;
    }
}
