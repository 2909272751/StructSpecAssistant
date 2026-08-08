using System.Diagnostics;
using System.Text.Json;

namespace StructSpecAssistant.Core;

/// <summary>Runs the bundled, local-only OCR workers during import. Worker failures are retained as non-evidence.</summary>
public sealed class LocalEvidenceCompiler
{
    private readonly string? _python;
    private readonly string _toolsRoot;

    public LocalEvidenceCompiler(string? toolsRoot = null, string? python = null)
    {
        _toolsRoot = toolsRoot ?? Path.Combine(Directory.GetCurrentDirectory(), "tools");
        _python = python ?? Environment.GetEnvironmentVariable("STRUCT_SPEC_PYTHON")
            ?? Path.Combine(Directory.GetCurrentDirectory(), ".tools", "rapidocr", "Scripts", "python.exe");
    }

    public async Task<(IReadOnlyList<TableRecord> Tables, IReadOnlyList<FigureRecord> Figures)> CompileAsync(
        IReadOnlyList<TableRecord> htmlTables, IReadOnlyList<FigureRecord> figures, string sourceHtmlPath, string contentRoot, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_python) || !File.Exists(_python)) return (htmlTables, figures);
        var tables = htmlTables.ToList();
        var compiledFigures = new List<FigureRecord>(figures.Count);
        foreach (var figure in figures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var imagePath = ResolveImagePath(sourceHtmlPath, figure.ImagePath, contentRoot);
            if (imagePath is null) { compiledFigures.Add(figure with { RecognitionStatus = "MissingSource" }); continue; }
            var kind = figure.Kind;
            if (kind == FigureKind.TableImage)
            {
                if (new FileInfo(imagePath).Length > 500 * 1024)
                {
                    compiledFigures.Add(figure with { Kind = FigureKind.TableImage, RecognitionStatus = "QueuedVisualFallback" });
                    continue;
                }
                var result = await RunWorkerAsync("table_worker.py", imagePath, cancellationToken);
                if (result is { Status: "compiled", Markdown: not null, PlainText: not null })
                {
                    tables.Add(new TableRecord(figure.Caption.Length == 0 ? "图片表格" : figure.Caption, figure.SourcePath, figure.Anchor, result.Markdown, result.PlainText));
                    compiledFigures.Add(figure with { Kind = FigureKind.TableImage, RecognitionConfidence = result.Confidence, RecognitionStatus = "Compiled" });
                }
                else compiledFigures.Add(figure with { RecognitionStatus = result?.Status ?? "WorkerFailed" });
            }
            else if (kind == FigureKind.Formula)
            {
                // Formula OCR runs as a resumable local post-processing queue. It must never
                // hold the 7k-page document import hostage on one malformed image.
                compiledFigures.Add(figure with { RecognitionStatus = "QueuedLocalFormula" });
            }
            else compiledFigures.Add(figure);
        }
        return (tables, compiledFigures);
    }

    private async Task<WorkerResult?> RunWorkerAsync(string script, string imagePath, CancellationToken cancellationToken)
    {
        var scriptPath = Path.Combine(_toolsRoot, script);
        if (!File.Exists(scriptPath)) return null;
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = _python!, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8, CreateNoWindow = true } };
        process.StartInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        process.StartInfo.ArgumentList.Add(scriptPath);
        process.StartInfo.ArgumentList.Add(imagePath);
        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var timeout = script.Equals("formula_worker.py", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromSeconds(45)
            : TimeSpan.FromSeconds(15);
        var exitTask = process.WaitForExitAsync(cancellationToken);
        if (await Task.WhenAny(exitTask, Task.Delay(timeout, cancellationToken)) != exitTask)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return new WorkerResult("TimedOut", null, null, null, null);
        }
        await exitTask;
        var output = await outputTask;
        var json = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(line => line.TrimStart().StartsWith('{'));
        if (json is null) return null;
        try { return JsonSerializer.Deserialize<WorkerResult>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }); }
        catch (JsonException) { return null; }
    }

    private static string? ResolveImagePath(string sourceHtmlPath, string source, string contentRoot)
    {
        var relative = Uri.UnescapeDataString(source.Trim().Split('?', '#')[0]).Replace('/', Path.DirectorySeparatorChar);
        var candidate = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceHtmlPath)!, relative));
        var root = Path.EndsInDirectorySeparator(contentRoot) ? contentRoot : contentRoot + Path.DirectorySeparatorChar;
        return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate) ? candidate : null;
    }

    private sealed record WorkerResult(string? Status, string? Markdown, string? PlainText, string? Latex, double? Confidence);
}
