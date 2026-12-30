using System.Text.Json;
using Cordis.Net.Loader;

namespace Dsh.Cli;

public sealed record ProfileManifest(IReadOnlyList<string> Bundles);

public sealed class ProfileStore
{
    public static readonly IReadOnlyDictionary<string, string[]> ShippedTemplates =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["web"] = ["dsh-base", "dsh-web-app"],
            ["headless"] = ["dsh-base", "dsh-headless"],
            ["sdk"] = ["dsh-base", "dsh-sdk-app"],
            ["sdk-minimal"] = ["dsh-sdk-minimal"],
            ["acp"] = ["dsh-base", "dsh-acp-app"]
        };

    private readonly string _dshHome;
    private readonly IReadOnlyDictionary<string, string> _builtinBundleYaml;

    public ProfileStore(string dshHome, IReadOnlyDictionary<string, string> builtinBundleYaml)
    {
        _dshHome = dshHome;
        _builtinBundleYaml = builtinBundleYaml;
    }

    public static string ResolveDshHome() =>
        Environment.GetEnvironmentVariable("DSH_HOME") is { Length: > 0 } env
            ? Path.GetFullPath(env)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dsh");

    public string GetProfileDir(string profile) => Path.Combine(_dshHome, "profiles", profile);
    public string GetHomePatchPath() => Path.Combine(_dshHome, "cordis.patch.yml");

    public void InitializeFromDefault(string targetProfile, string templateName)
    {
        if (!ShippedTemplates.TryGetValue(templateName, out var bundles))
            throw new ArgumentException($"dsh: unknown default profile '{templateName}'. Expected one of: {string.Join(", ", ShippedTemplates.Keys.Order())}");

        if (ShippedTemplates.ContainsKey(targetProfile))
            throw new ArgumentException($"dsh: profile '{targetProfile}' names a shipped profile and cannot be a custom reset target.");

        var profilesRoot = Path.Combine(_dshHome, "profiles");
        Directory.CreateDirectory(profilesRoot);

        var targetDir = Path.Combine(profilesRoot, targetProfile);
        var stagingDir = Path.Combine(profilesRoot, $".{targetProfile}.staging-{Guid.NewGuid():N}");
        var nextDir = Path.Combine(stagingDir, "next");
        var previousDir = Path.Combine(stagingDir, "previous");

        Directory.CreateDirectory(nextDir);
        WriteProfileSkeleton(nextDir, bundles);

        var movedPrevious = false;
        try
        {
            if (Directory.Exists(targetDir))
            {
                Directory.Move(targetDir, previousDir);
                movedPrevious = true;
            }

            Directory.Move(nextDir, targetDir);
        }
        catch (Exception moveError)
        {
            if (movedPrevious && !Directory.Exists(targetDir) && Directory.Exists(previousDir))
            {
                try { Directory.Move(previousDir, targetDir); }
                catch (Exception restoreError)
                {
                    throw new AggregateException(
                        $"dsh: failed replacing profile '{targetProfile}' and failed restoring previous copy (retained at '{previousDir}').",
                        moveError, restoreError);
                }
            }
            throw;
        }

        try { Directory.Delete(stagingDir, recursive: true); } catch { /* best-effort cleanup */ }
    }

    public IReadOnlyList<PatchLayer> CollectLayers(
        string profileName,
        bool defaultOnly,
        IReadOnlyList<string> cliPatches,
        string? fromDefaultProfile,
        string? provider = null)
    {
        if (fromDefaultProfile is not null)
            InitializeFromDefault(profileName, fromDefaultProfile);

        var profileDir = EnsureProfileInitialized(profileName);
        var manifest = ReadManifest(profileDir);
        var layers = new List<PatchLayer>();

        // 1. Bundle layers in profile manifest order.
        foreach (var bundle in manifest.Bundles)
        {
            if (_builtinBundleYaml.TryGetValue(bundle, out var yaml))
            {
                layers.Add(new PatchLayer(bundle, YamlPatchParser.Parse(yaml, bundle)));
            }
            else
            {
                var externalPatch = Path.Combine(profileDir, "bundles", bundle, "cordis.patch.yml");
                if (!File.Exists(externalPatch))
                    throw new FileNotFoundException($"dsh: bundle '{bundle}' could not be resolved.", externalPatch);

                layers.Add(new PatchLayer(bundle, YamlPatchParser.Parse(File.ReadAllText(externalPatch), externalPatch)));
            }
        }

        if (defaultOnly)
            return layers;

        // 1b. Explicit provider overlay (--provider or $DSH_PROVIDER). Never defaults to DeepSeek.
        if (!string.IsNullOrWhiteSpace(provider))
        {
            if (!ShippedBundles.TryGetProviderPatch(provider, out var normalized, out var providerYaml))
                throw new ArgumentException($"error: unknown --provider '{provider}' (expected: openai, anthropic, deepseek)");

            layers.Add(new PatchLayer($"provider:{normalized}", YamlPatchParser.Parse(providerYaml, $"provider:{normalized}")));
        }

        // 2. Profile's own cordis.patch.yml
        var profilePatch = Path.Combine(profileDir, "cordis.patch.yml");
        if (File.Exists(profilePatch))
            layers.Add(new PatchLayer(profilePatch, YamlPatchParser.Parse(File.ReadAllText(profilePatch), profilePatch)));

        // 3. Home-level $DSH_HOME/cordis.patch.yml (outranks per-profile layer)
        var homePatch = GetHomePatchPath();
        if (File.Exists(homePatch))
            layers.Add(new PatchLayer(homePatch, YamlPatchParser.Parse(File.ReadAllText(homePatch), homePatch)));

        // 4. Ordered --patch overlays in argv order
        foreach (var overlay in cliPatches)
        {
            var full = Path.GetFullPath(overlay);
            layers.Add(new PatchLayer(overlay, YamlPatchParser.Parse(File.ReadAllText(full), overlay)));
        }

        return layers;
    }

    private string EnsureProfileInitialized(string profileName)
    {
        var dir = GetProfileDir(profileName);
        if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "profile.json")))
            return dir;

        if (!ShippedTemplates.TryGetValue(profileName, out var bundles))
            throw new DirectoryNotFoundException(
                $"dsh: profile '{profileName}' does not exist under '{_dshHome}'. Create one with --from-default-profile <template>.");

        Directory.CreateDirectory(dir);
        WriteProfileSkeleton(dir, bundles);
        return dir;
    }

    private static void WriteProfileSkeleton(string dir, string[] bundles)
    {
        var json = JsonSerializer.Serialize(new ProfileManifest(bundles), CliJsonContext.Default.ProfileManifest);
        File.WriteAllText(Path.Combine(dir, "profile.json"), json);
        File.WriteAllText(Path.Combine(dir, "cordis.patch.yml"), "# User profile patch overrides\n[]\n");
    }

    private static ProfileManifest ReadManifest(string dir)
    {
        var json = File.ReadAllText(Path.Combine(dir, "profile.json"));
        try
        {
            return JsonSerializer.Deserialize(json, CliJsonContext.Default.ProfileManifest)
                ?? throw new FormatException($"Invalid profile.json in '{dir}'.");
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Invalid profile.json in '{dir}': {ex.Message}", ex);
        }
    }
}
