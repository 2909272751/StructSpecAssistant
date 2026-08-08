using System.Security.Cryptography;

namespace StructSpecAssistant.Core;

/// <summary>
/// Turns extracted image references into V2 ledger records before any OCR is started.
/// Every record keeps the original page anchor; only table/formula candidates enter the
/// local worker queue, and diagrams are explicitly non-data evidence.
/// </summary>
public static class V2EvidenceDiscovery
{
    public static async Task RegisterAsync(
        V2EvidenceStore store,
        string contentRoot,
        string documentId,
        IReadOnlyList<FigureRecord> figures,
        CancellationToken cancellationToken = default)
    {
        foreach (var figure in figures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var kind = ToV2Kind(figure.Kind);
            var path = ResolveImagePath(contentRoot, figure.SourcePath, figure.ImagePath);
            if (path is null)
            {
                await store.RegisterMissingSourceAsync(documentId, figure.SourcePath, figure.Anchor, kind, figure.ImagePath, figure.Caption, cancellationToken);
                continue;
            }

            var hash = await ComputeSha256Async(path, cancellationToken);
            await store.DiscoverAsync(hash, kind, path, cancellationToken);
            await store.AttachReferenceAsync(hash, documentId, figure.SourcePath, figure.Anchor, figure.Caption, cancellationToken);
            await store.ClassifyOrFlagConflictAsync(hash, kind, cancellationToken);
        }
    }

    private static EvidenceKindV2 ToV2Kind(FigureKind kind) => kind switch
    {
        FigureKind.TableImage => EvidenceKindV2.Table,
        FigureKind.Formula => EvidenceKindV2.Formula,
        FigureKind.Diagram => EvidenceKindV2.Diagram,
        _ => EvidenceKindV2.Generic
    };

    private static string? ResolveImagePath(string contentRoot, string sourcePath, string imageReference)
    {
        var decoded = Uri.UnescapeDataString(imageReference.Trim().Split('?', '#')[0]).Replace('/', Path.DirectorySeparatorChar);
        var page = Path.GetFullPath(Path.Combine(contentRoot, sourcePath.Replace('/', Path.DirectorySeparatorChar)));
        var candidate = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(page)!, decoded));
        var root = Path.EndsInDirectorySeparator(contentRoot) ? contentRoot : contentRoot + Path.DirectorySeparatorChar;
        return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate) ? candidate : null;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken)).ToLowerInvariant();
    }
}
