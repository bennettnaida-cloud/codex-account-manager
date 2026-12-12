using System.Text.Json;

namespace CodexAccountManager;

internal static partial class CodexNativeFastBridge
{
    // The detached helper serves one verified desktop process at a time.
    private static bool _useManagedApiPicker;
    private static IEnumerable<RendererPatchProfile> ActiveChunkProfiles() =>
        ChunkRendererProfiles.Where(p => _useManagedApiPicker ||
            !p.Name.StartsWith("rspack-26.1209-", StringComparison.Ordinal));

    // Rspack duplicates composer modules across lazy chunks. Match a reviewed
    // hook and every model lookup in the same file, including the draft picker.
    private static readonly RendererPatchProfile[] ChunkRendererProfiles =
        [.. LoadChunkProfiles("26.1120"), .. LoadChunkProfiles("26.1209")];

    private static RendererPatchProfile[] LoadChunkProfiles(string version)
    {
        using var stream = typeof(CodexNativeFastBridge).Assembly.GetManifestResourceStream(
            $"CodexAccountManager.NativeFastContracts.{version}.json") ??
            throw new InvalidOperationException("Missing native Fast chunk contracts.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.EnumerateArray().Select(row => new RendererPatchProfile(
            $"rspack-{version}-" + row.GetProperty("url").GetString()!.Split('/')[^1],
            row.GetProperty("url").GetString()!,
            row.GetProperty("sourceSha256").GetString()!,
            row.GetProperty("patches").EnumerateArray().Select(p => (
                p.GetProperty("name").GetString()!, p.GetProperty("original").GetString()!,
                p.GetProperty("patched").GetString()!)).ToArray(),
            [], row.GetProperty("patchedSha256").GetString()!)).ToArray();
    }

    private static bool IsReviewedChunkUrl(string? url) =>
        ChunkRendererProfiles.Any(p => p.BundleUrl == url);

    internal static void ValidateChunkContracts(string? fixtureDirectory = null)
    {
        if (ChunkRendererProfiles.Length == 0 ||
            ChunkRendererProfiles.Select(p => p.BundleUrl).Distinct().Count() != ChunkRendererProfiles.Length)
            throw new InvalidOperationException("Duplicate or missing native Fast chunk contracts.");
        var verified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in ChunkRendererProfiles)
        {
            var draft = profile.Name == "rspack-26.1209-906517.828ed7f9a6.js";
            var picker = profile.Name == "rspack-26.1209-440541.547c4916e6.js";
            if (profile.PatchContract.Length != (draft ? 2 : 3) || profile.SourceSha256.Length != 64 ||
                profile.PatchContract[0].Name != (picker ? "current-model-options" : "api-access-hook") ||
                profile.PatchContract[1].Name != (picker ? "current-model-selection" : "api-model-tier-0") ||
                (!draft && profile.PatchContract[2].Name != (picker ? "current-model-picker" : "api-model-tier-1")) ||
                profile.PatchedSha256?.Length != 64 ||
                !IsRendererBundleUrlForPage("app://-/index.html", profile.BundleUrl) ||
                IsRendererBundleUrlForPage("app://other/", profile.BundleUrl) ||
                IsReviewedChunkUrl(profile.BundleUrl + "?changed=1"))
                throw new InvalidOperationException("Invalid native Fast chunk contract.");
            if (fixtureDirectory == null) continue;
            var file = Path.Combine(fixtureDirectory, profile.BundleUrl.Split('/')[^1]);
            if (!File.Exists(file)) continue;
            verified.Add(profile.Name);
            var source = File.ReadAllText(file);
            if (SourceFingerprint(source) != profile.SourceSha256 ||
                PatchRendererSource(profile, source, out var patched).Status != RendererPatchStatus.Patched ||
                SourceFingerprint(patched) != profile.PatchedSha256 ||
                PatchRendererSource(profile, patched, out _).Status != RendererPatchStatus.AlreadyPatched ||
                RendererSourceMatchesProfile(profile, source + " ", SourceFingerprint(source + " "), out _, out _))
                throw new InvalidOperationException("Native Fast chunk fingerprint/round-trip validation failed.");
        }
        if (fixtureDirectory != null && (verified.Count == 0 || ChunkRendererProfiles
                .GroupBy(p => p.Name.Split('-')[1])
                .Any(g => g.Any(p => verified.Contains(p.Name)) && g.Any(p => !verified.Contains(p.Name)))))
            throw new InvalidOperationException("The fixture directory must contain a complete reviewed release.");
    }
}
