using System.Text.Json;

namespace StructSpecAssistant.Core;

/// <summary>
/// The only publication gate for a V2 library build. A library with unresolved image
/// evidence is intentionally left in its staging directory and can never advertise
/// itself as ready to the desktop reader.
/// </summary>
public sealed record V2BuildManifest(
    string State,
    DateTimeOffset UpdatedUtc,
    string SourceChm,
    bool ContentComplete,
    int PagesProcessed,
    int ClausesImported,
    V2EvidenceSummary Evidence);

public static class V2BuildManifestWriter
{
    public const string Building = "building";
    public const string AwaitingEvidence = "awaiting-evidence";
    public const string Ready = "ready";

    public static bool CanPublish(V2EvidenceSummary evidence) =>
        evidence.PendingLocal == 0
        && evidence.PendingReview == 0
        && evidence.Candidates == 0
        && evidence.MissingSource == 0;

    public static V2BuildManifest Create(string sourceChm, bool contentComplete, int pagesProcessed, int clausesImported, V2EvidenceSummary evidence) =>
        new(contentComplete && CanPublish(evidence) ? Ready : contentComplete ? AwaitingEvidence : Building, DateTimeOffset.UtcNow, sourceChm, contentComplete, pagesProcessed, clausesImported, evidence);

    public static async Task WriteAsync(string buildRoot, V2BuildManifest manifest, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(buildRoot);
        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(Path.Combine(buildRoot, "manifest.v2.json"), json, cancellationToken);
    }

    public static void EnsureReadyToPublish(V2BuildManifest manifest)
    {
        if (!string.Equals(manifest.State, Ready, StringComparison.Ordinal))
            throw new InvalidOperationException("The V2 library still has unresolved evidence and cannot be published.");
    }
}
