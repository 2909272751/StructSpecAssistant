using System.Diagnostics;
using System.Text.Json;

namespace StructSpecAssistant.Core;

/// <summary>Bounded local-only worker. Low-confidence payloads are preserved as
/// review drafts by the V2 ledger; this type never publishes evidence itself.</summary>
public sealed class LocalEvidenceJobWorker
{
    // Paddle's CPU model is reliable but suffers from contention when several model
    // instances initialize at once. RapidOCR remains parallel; structure inference is
    // deliberately serialized so a missing score is a real model failure, not a race.
    private static readonly SemaphoreSlim PaddleStructureGate = new(1, 1);
    private readonly string _python;
    private readonly string _paddlePython;
    private readonly string _paddleTextPython;
    private readonly string _toolsRoot;

    public LocalEvidenceJobWorker(string? toolsRoot = null, string? python = null)
    {
        var projectRoot = FindProjectRoot();
        _toolsRoot = toolsRoot ?? Path.Combine(projectRoot, "tools");
        _python = python ?? Environment.GetEnvironmentVariable("STRUCT_SPEC_PYTHON")
            ?? Path.Combine(projectRoot, ".tools", "rapidocr", "Scripts", "python.exe");
        _paddlePython = Environment.GetEnvironmentVariable("STRUCT_SPEC_PADDLE_PYTHON")
            ?? Path.Combine(projectRoot, ".tools", "paddleocr", "Scripts", "python.exe");
        _paddleTextPython = Environment.GetEnvironmentVariable("STRUCT_SPEC_PADDLE_TEXT_PYTHON")
            ?? Path.Combine(projectRoot, ".tools", "paddleocr-text", "Scripts", "python.exe");
    }

    public async Task<LocalEvidenceWorkerResult> CompileAsync(EvidenceJob job, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_python)) return new(false, null, null, null, null, null, "Local OCR runtime is unavailable.");
        var script = job.FigureKind == nameof(FigureKind.TableImage) ? "table_worker.py" : "formula_worker.py";
        var scriptPath = Path.Combine(_toolsRoot, script);
        if (!File.Exists(scriptPath)) return new(false, null, null, null, null, null, $"Local recognition script is unavailable: {script}");

        // Several OpenCV builds cannot open Chinese Windows paths reliably. Copy each
        // claimed image to a deterministic ASCII scratch path without changing source.
        var extension = Path.GetExtension(job.ImagePath);
        var scratch = Path.Combine(Path.GetTempPath(), "StructSpecAssistant", "evidence", job.ContentHash + extension);
        Directory.CreateDirectory(Path.GetDirectoryName(scratch)!);
        if (!File.Exists(scratch)) File.Copy(job.ImagePath, scratch, overwrite: false);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _python,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                CreateNoWindow = true
            }
        };
        process.StartInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        process.StartInfo.ArgumentList.Add(scriptPath);
        process.StartInfo.ArgumentList.Add(scratch);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        var timeout = job.FigureKind == nameof(FigureKind.Formula) ? TimeSpan.FromSeconds(45) : TimeSpan.FromSeconds(20);
        var exit = process.WaitForExitAsync(cancellationToken);
        if (await Task.WhenAny(exit, Task.Delay(timeout, cancellationToken)) != exit)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return new(false, null, null, null, null, null, $"Local recognition timed out after {timeout.TotalSeconds:0} seconds.");
        }
        await exit;
        var output = await stdout;
        var error = await stderr;
        var json = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(line => line.TrimStart().StartsWith('{'));
        if (json is null) return new(false, null, null, null, null, null, string.IsNullOrWhiteSpace(error) ? "Local OCR returned no JSON result." : error.Trim());
        try
        {
            var result = JsonSerializer.Deserialize<WorkerPayload>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (result is not null && job.FigureKind == nameof(FigureKind.TableImage))
            {
                var paddleDraft = await TryCreatePaddleStructureDraftAsync(scratch, cancellationToken);
                if (paddleDraft is not null)
                    result = result with { DraftHtml = paddleDraft.Html, StructureConfidence = paddleDraft.Confidence };
                var agreement = await TryComparePaddleTextAsync(scratch, result.OcrBlocks, cancellationToken);
                if (agreement is not null)
                    result = result with { TextAgreement = agreement.AllMatch };
            }
            if (result is null || !string.Equals(result.Status, "compiled", StringComparison.OrdinalIgnoreCase))
                return new(false, result?.Markdown, result?.Latex, result?.DraftHtml, result?.Confidence, result?.StructureConfidence, result?.Status ?? "Local OCR failed.", result?.TextAgreement);
            if (job.FigureKind == nameof(FigureKind.TableImage) && IsTable(result.Markdown))
                return new(true, result.Markdown, null, result.DraftHtml, result.Confidence, result.StructureConfidence, null, result.TextAgreement);
            if (job.FigureKind == nameof(FigureKind.Formula) && IsLatex(result.Latex))
                return new(true, null, result.Latex, result.DraftHtml, result.Confidence, result.StructureConfidence, null, result.TextAgreement);
            return new(false, result.Markdown, result.Latex, result.DraftHtml, result.Confidence, result.StructureConfidence, "Local result did not meet the minimum writeback structure.", result.TextAgreement);
        }
        catch (JsonException)
        {
            return new(false, null, null, null, null, null, "Local OCR returned invalid JSON.");
        }
        finally
        {
            try { File.Delete(scratch); } catch (IOException) { }
        }
    }

    private static bool IsTable(string? value) => !string.IsNullOrWhiteSpace(value) && value.Count(c => c == '|') >= 6 && value.Contains('\n');
    private static bool IsLatex(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length is >= 3 and <= 4000;

    private async Task<PaddleStructureDraft?> TryCreatePaddleStructureDraftAsync(string imagePath, CancellationToken cancellationToken)
    {
        var script = Path.Combine(_toolsRoot, "paddle_table_structure_worker.py");
        if (!File.Exists(_paddlePython) || !File.Exists(script)) return null;
        await PaddleStructureGate.WaitAsync(cancellationToken);
        try
        {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _paddlePython,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                CreateNoWindow = true
            }
        };
        process.StartInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        process.StartInfo.Environment["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True";
        process.StartInfo.ArgumentList.Add(script);
        process.StartInfo.ArgumentList.Add(imagePath);
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        var exit = process.WaitForExitAsync(cancellationToken);
        if (await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(45), cancellationToken)) != exit)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return null;
        }
        await exit;
        var output = await stdout;
        _ = await stderr;
        var json = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(line => line.TrimStart().StartsWith('{'));
        if (json is null) return null;
        try
        {
            var payload = JsonSerializer.Deserialize<PaddleStructurePayload>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return string.IsNullOrWhiteSpace(payload?.DraftHtml) ? null : new PaddleStructureDraft(payload.DraftHtml, payload.Confidence);
        }
        catch (JsonException)
        {
            return null;
        }
        }
        finally
        {
            PaddleStructureGate.Release();
        }
    }

    private async Task<TextAgreement?> TryComparePaddleTextAsync(string imagePath, JsonElement? blocks, CancellationToken cancellationToken)
    {
        var script = Path.Combine(_toolsRoot, "paddle_text_compare_worker.py");
        if (!File.Exists(_paddleTextPython) || !File.Exists(script) || blocks is null || blocks.Value.ValueKind != JsonValueKind.Array) return null;
        var input = Path.Combine(Path.GetTempPath(), "StructSpecAssistant", "evidence", $"{Guid.NewGuid():N}.blocks.json");
        await File.WriteAllTextAsync(input, blocks.Value.GetRawText(), System.Text.Encoding.UTF8, cancellationToken);
        try
        {
            using var process = new Process { StartInfo = new ProcessStartInfo { FileName = _paddleTextPython, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8, CreateNoWindow = true } };
            process.StartInfo.Environment["PYTHONIOENCODING"] = "utf-8";
            process.StartInfo.Environment["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True";
            process.StartInfo.ArgumentList.Add(script); process.StartInfo.ArgumentList.Add(imagePath); process.StartInfo.ArgumentList.Add(input);
            process.Start();
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken); var stderr = process.StandardError.ReadToEndAsync(cancellationToken); var exit = process.WaitForExitAsync(cancellationToken);
            if (await Task.WhenAny(exit, Task.Delay(TimeSpan.FromSeconds(90), cancellationToken)) != exit) { try { process.Kill(true); } catch (InvalidOperationException) { } return null; }
            await exit; var output = await stdout; _ = await stderr;
            var json = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(line => line.TrimStart().StartsWith('{'));
            var payload = json is null ? null : JsonSerializer.Deserialize<TextComparisonPayload>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return payload?.Status == "ok" ? new TextAgreement(payload.Compared, payload.Matched, payload.AllMatch) : null;
        }
        catch (JsonException) { return null; }
        finally { try { File.Delete(input); } catch (IOException) { } }
    }

    private static string FindProjectRoot()
    {
        foreach (var root in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var cursor = new DirectoryInfo(root);
            for (var i = 0; cursor is not null && i < 6; i++, cursor = cursor.Parent)
            {
                if (Directory.Exists(Path.Combine(cursor.FullName, ".tools")) && Directory.Exists(Path.Combine(cursor.FullName, "tools"))) return cursor.FullName;
                var nested = Path.Combine(cursor.FullName, "结构规范助手");
                if (Directory.Exists(Path.Combine(nested, ".tools")) && Directory.Exists(Path.Combine(nested, "tools"))) return nested;
            }
        }
        return Directory.GetCurrentDirectory();
    }

    private sealed record WorkerPayload(string? Status, string? Markdown, string? PlainText, string? Latex, string? DraftHtml, double? Confidence, double? StructureConfidence = null, JsonElement? OcrBlocks = null, bool? TextAgreement = null);
    private sealed record TextComparisonPayload(string? Status, int Compared, int Matched, bool AllMatch);
    private sealed record TextAgreement(int Compared, int Matched, bool AllMatch);
    private sealed record PaddleStructurePayload(string? Status, string? DraftHtml, double? Confidence);
    private sealed record PaddleStructureDraft(string Html, double? Confidence);
}

public sealed record LocalEvidenceWorkerResult(bool Success, string? Markdown, string? Latex, string? DraftHtml, double? Confidence, double? StructureConfidence, string? Error, bool? TextAgreement = null);
