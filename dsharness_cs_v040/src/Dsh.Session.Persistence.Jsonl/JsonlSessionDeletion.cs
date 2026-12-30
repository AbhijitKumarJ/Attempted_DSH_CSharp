namespace Dsh.Session.Persistence.Jsonl;

/// <summary>
/// Atomic deletion helpers ported from <c>@deepseek-ai/dsh-session-persistence-jsonl/deletion</c>.
/// Renames target files to a sibling <c>~deleting-</c> residue name before unlinking so
/// lookups stop observing the session in a single filesystem step.
/// </summary>
internal static class JsonlSessionDeletion
{
    public const string ResidueInfix = "~deleting-";

    public static bool IsDeletionResidue(string fileName) =>
        fileName.Contains(ResidueInfix, StringComparison.Ordinal);

    public static bool TryDeleteFileAtomically(string path)
    {
        if (!File.Exists(path))
            return false;

        var residue = $"{path}{ResidueInfix}{Guid.NewGuid():N}";
        try
        {
            File.Move(path, residue, overwrite: false);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        try
        {
            File.Delete(residue);
        }
        catch (IOException)
        {
            // Session is already invisible to every lookup; residue can be cleaned on later listing.
        }
        return true;
    }

    public static void CleanupResidueDirectory(string rootDirectory)
    {
        if (!Directory.Exists(rootDirectory))
            return;

        foreach (var entry in Directory.EnumerateFiles(rootDirectory))
        {
            if (!IsDeletionResidue(Path.GetFileName(entry)))
                continue;
            try
            {
                File.Delete(entry);
            }
            catch (IOException)
            {
                // Best-effort cleanup only.
            }
        }
    }
}
