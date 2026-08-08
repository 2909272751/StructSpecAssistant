using System.Diagnostics;
using System.Text.Json;

namespace StructSpecAssistant.Core;

/// <summary>Uses the local grid detector to route likely tables to OCR without treating
/// every uncaptioned image as a table, formula, or diagram.</summary>
public sealed class V2GenericEvidenceTriageRunner
{
    private readonly V2EvidenceStore _store;
    private readonly string _python;
    private readonly string _script;

    public V2GenericEvidenceTriageRunner(V2EvidenceStore store, string? projectRoot = null)
    {
        _store = store;
        var root = projectRoot ?? FindProjectRoot();
        _python = Environment.GetEnvironmentVariable("STRUCT_SPEC_PYTHON") ?? Path.Combine(root, ".tools", "rapidocr", "Scripts", "python.exe");
        _script = Path.Combine(root, "tools", "visual_classifier.py");
    }

    public async Task<V2GenericTriageResult> RunAsync(int count, int parallelism, CancellationToken cancellationToken = default)
    {
        if (count is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(count));
        if (parallelism is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(parallelism));
        var items = await _store.GetPendingGenericReviewAsync(count, cancellationToken);
        var tables = 0;
        var keptForReview = 0;
        var failures = 0;
        await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken }, async (item, token) =>
        {
            var gate = await DetectTableAsync(item, token);
            if (!gate.Evaluated)
            {
                Interlocked.Increment(ref failures);
                return;
            }
            if (gate.IsTable)
            {
                await _store.QueueGenericAsLocalTableAsync(item.ContentHash, gate.Confidence, token);
                Interlocked.Increment(ref tables);
            }
            else
            {
                await _store.MarkGenericTriageCompleteAsync(item.ContentHash, token);
                Interlocked.Increment(ref keptForReview);
            }
        });
        return new V2GenericTriageResult(items.Count, tables, keptForReview, failures, await _store.GetSummaryAsync(cancellationToken));
    }

    private async Task<(bool Evaluated, bool IsTable, double Confidence)> DetectTableAsync(V2EvidenceArtifactRef item, CancellationToken cancellationToken)
    {
        if (!File.Exists(_python) || !File.Exists(_script) || !File.Exists(item.ImagePath)) return (false, false, 0);
        var extension = Path.GetExtension(item.ImagePath);
        var scratch = Path.Combine(Path.GetTempPath(), "StructSpecAssistant", "triage", item.ContentHash + extension);
        Directory.CreateDirectory(Path.GetDirectoryName(scratch)!);
        try
        {
            File.Copy(item.ImagePath, scratch, overwrite: true);
            using var process = new Process { StartInfo = new ProcessStartInfo { FileName = _python, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true } };
            process.StartInfo.ArgumentList.Add(_script);
            process.StartInfo.ArgumentList.Add(scratch);
            process.Start();
            var output = await process.StandardOutput.ReadToEndAsync(cancellationToken);
            var exit = process.WaitForExitAsync(cancellationToken);
            if (await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(10), cancellationToken)) != exit)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return (false, false, 0);
            }
            var json = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(line => line.TrimStart().StartsWith('{'));
            var result = json is null ? null : JsonSerializer.Deserialize<LayoutGateResult>(json);
            return (result is not null, string.Equals(result?.Status, "table", StringComparison.OrdinalIgnoreCase), result?.Confidence ?? 0);
        }
        catch { return (false, false, 0); }
        finally { try { File.Delete(scratch); } catch (IOException) { } }
    }

    private static string FindProjectRoot()
    {
        foreach (var root in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var cursor = new DirectoryInfo(root);
            for (var i = 0; cursor is not null && i < 6; i++, cursor = cursor.Parent)
                if (Directory.Exists(Path.Combine(cursor.FullName, ".tools")) && Directory.Exists(Path.Combine(cursor.FullName, "tools"))) return cursor.FullName;
        }
        return Directory.GetCurrentDirectory();
    }

    private sealed record LayoutGateResult(string? Status, double? Confidence);
}

public sealed record V2GenericTriageResult(int Scanned, int RoutedToTableOcr, int KeptForReview, int Failures, V2EvidenceSummary Summary);
