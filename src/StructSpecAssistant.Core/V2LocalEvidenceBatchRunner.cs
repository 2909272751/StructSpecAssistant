namespace StructSpecAssistant.Core;

/// <summary>
/// Runs a bounded, local-only compilation batch against a V2 staging build. Successful
/// output remains CandidateLocal; it cannot become answer evidence without verification.
/// </summary>
public sealed class V2LocalEvidenceBatchRunner
{
    private readonly V2EvidenceStore _store;
    private readonly LocalEvidenceJobWorker _worker;

    public V2LocalEvidenceBatchRunner(V2EvidenceStore store, LocalEvidenceJobWorker? worker = null)
    {
        _store = store;
        _worker = worker ?? new LocalEvidenceJobWorker();
    }

    public async Task<V2LocalBatchResult> RunAsync(int count, int parallelism, CancellationToken cancellationToken = default)
    {
        if (count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(count));
        if (parallelism is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(parallelism));
        await _store.RecoverExpiredLocalLeasesAsync(cancellationToken);
        var candidates = 0;
        var review = 0;
        var claimed = 0;
        while (claimed < count)
        {
            // Do not pre-claim an entire long batch: Paddle text comparison can take
            // tens of seconds per image. A two-wave window keeps every 5-minute lease
            // safely inside its execution budget.
            var leases = new List<V2EvidenceLease>(Math.Min(parallelism * 2, count - claimed));
            for (var index = 0; index < parallelism * 2 && claimed + leases.Count < count; index++)
            {
                var lease = await _store.ClaimNextLocalAsync("local-ocr", TimeSpan.FromMinutes(5), cancellationToken);
                if (lease is null) break;
                leases.Add(lease);
            }
            if (leases.Count == 0) break;
            claimed += leases.Count;
            await Parallel.ForEachAsync(leases, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken }, async (lease, token) =>
            {
                try
                {
                    var job = new EvidenceJob(
                    lease.ContentHash,
                    lease.Kind == EvidenceKindV2.Table ? nameof(FigureKind.TableImage) : nameof(FigureKind.Formula),
                    lease.ImagePath,
                    "Running", 0, lease.LeaseToken, lease.ExpiresUtc, null, null);
                var result = await _worker.CompileAsync(job, token);
                var threshold = lease.Kind == EvidenceKindV2.Table ? 0.70 : 0.95;
                var tableConsensus = lease.Kind != EvidenceKindV2.Table
                    || (result.TextAgreement == true && result.StructureConfidence is double structure && structure >= 0.97);
                if (result.Success && result.Confidence is double confidence && confidence >= threshold && tableConsensus)
                {
                    await _store.MarkLocalCandidateAsync(lease.ContentHash, lease.LeaseToken, result.Markdown, result.Latex, confidence, lease.Kind == EvidenceKindV2.Table ? "local-consensus-v1" : "local-worker-v2", token);
                    Interlocked.Increment(ref candidates);
                }
                else
                {
                    var reason = result.Success
                        ? tableConsensus ? $"Local result confidence {result.Confidence?.ToString("0.000") ?? "unknown"} is below {threshold:0.00}." : "RapidOCR and PaddleOCR text/structure consensus was not reached."
                        : result.Error ?? "Local worker did not return a reliable result.";
                    await _store.SendLocalRunToReviewAsync(lease.ContentHash, lease.LeaseToken, reason, result.Markdown, result.Latex, result.DraftHtml, result.Confidence, result.StructureConfidence, token);
                    Interlocked.Increment(ref review);
                }
                }
                catch (Exception exception)
                {
                    try
                    {
                        await _store.SendLocalRunToReviewAsync(lease.ContentHash, lease.LeaseToken, exception.Message, cancellationToken: token);
                        Interlocked.Increment(ref review);
                    }
                    catch (InvalidOperationException)
                    {
                        // A cancellation/expired lease remains recoverable and is never promoted.
                    }
                }
            });
        }
        return new V2LocalBatchResult(claimed, candidates, review, await _store.GetSummaryAsync(cancellationToken));
    }
}

public sealed record V2LocalBatchResult(int Claimed, int Candidates, int SentToReview, V2EvidenceSummary Summary);
