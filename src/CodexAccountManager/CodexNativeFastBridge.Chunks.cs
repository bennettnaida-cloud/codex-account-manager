using System.Text.Json;

namespace CodexAccountManager;

internal static partial class CodexNativeFastBridge
{
    // Rspack duplicates the same composer modules across lazy chunks. Each reviewed
    // chunk contains both the access hook and the selection/request logic; never
    // apply an access-only patch or guess an unknown release's minified symbols.
    private static readonly RendererPatchProfile[] ChunkRendererProfiles = LoadChunkProfiles();

    private static RendererPatchProfile[] LoadChunkProfiles()
    {
        using var stream = typeof(CodexNativeFastBridge).Assembly.GetManifestResourceStream(
            "CodexAccountManager.NativeFastContracts.26.1120.json") ??
            throw new InvalidOperationException("Missing native Fast chunk contracts.");
        using var document = JsonDocument.Parse(stream);
        return document.RootElement.EnumerateArray().Select(row => new RendererPatchProfile(
            "rspack-26.1120-" + row.GetProperty("url").GetString()!.Split('/')[^1],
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
        foreach (var profile in ChunkRendererProfiles)
        {
            if (profile.PatchContract.Length != 3 || profile.SourceSha256.Length != 64 ||
                profile.PatchedSha256?.Length != 64 ||
                !IsRendererBundleUrlForPage("app://-/index.html", profile.BundleUrl) ||
                IsRendererBundleUrlForPage("app://other/", profile.BundleUrl) ||
                IsReviewedChunkUrl(profile.BundleUrl + "?changed=1"))
                throw new InvalidOperationException("Invalid native Fast chunk contract.");
            if (fixtureDirectory == null) continue;
            var source = File.ReadAllText(Path.Combine(fixtureDirectory, profile.BundleUrl.Split('/')[^1]));
            if (SourceFingerprint(source) != profile.SourceSha256 ||
                PatchRendererSource(profile, source, out var patched).Status != RendererPatchStatus.Patched ||
                SourceFingerprint(patched) != profile.PatchedSha256 ||
                PatchRendererSource(profile, patched, out _).Status != RendererPatchStatus.AlreadyPatched ||
                RendererSourceMatchesProfile(profile, source + " ", SourceFingerprint(source + " "), out _, out _))
                throw new InvalidOperationException("Native Fast chunk fingerprint/round-trip validation failed.");
        }
    }
}
