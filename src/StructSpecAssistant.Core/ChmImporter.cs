using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

public sealed class ChmImporter
{
    private static readonly HashSet<string> HtmlExtensions = new(StringComparer.OrdinalIgnoreCase) { ".htm", ".html" };
    private static readonly HashSet<string> AssetExtensions = new(StringComparer.OrdinalIgnoreCase) { ".gif", ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".css" };

    public async Task<ImportReport> ImportAsync(ImportOptions options, IProgress<ImportProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(options.SourceChmPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.LibraryPath);
        if (!File.Exists(options.SourceChmPath)) throw new FileNotFoundException("找不到 CHM 文件。", options.SourceChmPath);

        var libraryRoot = Path.GetFullPath(options.LibraryPath);
        var stagingRoot = FindResumableStagingRoot(libraryRoot);
        var sourceInfo = new FileInfo(options.SourceChmPath);
        var cacheKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{Path.GetFullPath(options.SourceChmPath)}|{sourceInfo.Length}|{sourceInfo.LastWriteTimeUtc.Ticks}")))[..20];
        var extractionRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StructSpecAssistant", "ExtractionCache", cacheKey, "chm");
        try
        {
            progress?.Report(new ImportProgress("正在解包 CHM", 0, 1));
            if (!File.Exists(Path.Combine(extractionRoot, ".complete")))
            {
                Directory.CreateDirectory(extractionRoot);
                await ExtractAsync(options.SourceChmPath, extractionRoot, cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(extractionRoot, ".complete"), "ok", cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();

            var sourceFiles = Directory.EnumerateFiles(extractionRoot, "*", SearchOption.AllDirectories)
                .Select(path => (Path: path, Extension: Path.GetExtension(path)))
                .ToList();
            var htmlFiles = sourceFiles.Where(file => HtmlExtensions.Contains(file.Extension)).Select(file => file.Path).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
            var sourceHtmlFileCount = htmlFiles.Count;
            if (options.MaxPages is int maxPages) htmlFiles = htmlFiles.Take(maxPages).ToList();
            if (htmlFiles.Count == 0) throw new InvalidDataException("CHM 中没有可导入的 HTML 页面。");

            var assetsRoot = Path.Combine(stagingRoot, "content");
            Directory.CreateDirectory(assetsRoot);
            var assets = sourceFiles.Where(file => AssetExtensions.Contains(file.Extension));
            if (options.MaxPages is not null)
            {
                var selectedRoots = htmlFiles.Select(path => Path.GetDirectoryName(path)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                assets = assets.Where(asset => selectedRoots.Any(root => asset.Path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
            }
            foreach (var asset in assets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(extractionRoot, asset.Path);
                var target = SafeTargetPath(assetsRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (File.Exists(target)) continue;
                if (asset.Extension.Equals(".css", StringComparison.OrdinalIgnoreCase))
                {
                    var css = await ReadChmTextAsync(asset.Path, cancellationToken);
                    await File.WriteAllTextAsync(target, HtmlSanitizer.SanitizeCss(css), new UTF8Encoding(false), cancellationToken);
                }
                else
                {
                    File.Copy(asset.Path, target, overwrite: true);
                }
            }

            var database = new LibraryDatabase(Path.Combine(stagingRoot, "library.sqlite"));
            await database.InitializeAsync(cancellationToken);
            V2EvidenceStore? v2Evidence = null;
            if (options.UseV2EvidenceLedger)
            {
                v2Evidence = new V2EvidenceStore(Path.Combine(stagingRoot, "evidence.v2.sqlite"));
                await v2Evidence.InitializeAsync(cancellationToken);
            }
            var clausesImported = 0;
            var pagesNeedingReview = 0;
            var resourceCatalogues = 0;
            var frontMatterPages = 0;
            var systemPlaceholders = 0;
            var tablesImported = 0;
            var figuresImported = 0;
            var evidenceCompiler = options.UseV2EvidenceLedger ? null : new LocalEvidenceCompiler();
            for (var index = 0; index < htmlFiles.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourcePath = htmlFiles[index];
                var relative = Path.GetRelativePath(extractionRoot, sourcePath).Replace('\\', '/');
                progress?.Report(new ImportProgress("正在净化与切分条文", index + 1, htmlFiles.Count, relative));
                var librarySourcePath = $"content/{relative}";
                if (await database.IsSourceProcessedAsync(options.DocumentName, options.DocumentVersion, librarySourcePath, cancellationToken)) continue;
                var html = await ReadChmTextAsync(sourcePath, cancellationToken);
                var (clauseHtml, clauses) = ClauseParser.Parse(HtmlSanitizer.Sanitize(html));
                var (safeHtml, tables, figures) = HtmlEvidenceExtractor.Extract(clauseHtml, librarySourcePath);
                var target = SafeTargetPath(assetsRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllTextAsync(target, safeHtml, new UTF8Encoding(false), cancellationToken);
                if (v2Evidence is not null)
                {
                    await V2EvidenceDiscovery.RegisterAsync(v2Evidence, stagingRoot, $"{options.DocumentName}|{options.DocumentVersion}", figures, cancellationToken);
                }
                else
                {
                    (tables, figures) = await evidenceCompiler!.CompileAsync(tables, figures, target, assetsRoot, cancellationToken);
                }
                clausesImported += clauses.Count;
                var chapter = Path.GetDirectoryName(relative)?.Replace('\\', '/') ?? string.Empty;
                tablesImported += tables.Count;
                figuresImported += figures.Count;
                await database.ReplaceEvidenceAsync(options.DocumentName, options.DocumentVersion, librarySourcePath, tables, figures, cancellationToken);
                if (clauses.Count > 0)
                {
                    await database.ReplacePageAsync(options.DocumentName, options.DocumentVersion, chapter, librarySourcePath, clauses, cancellationToken);
                }
                else
                {
                    var classification = PageClassifier.Classify(safeHtml, Path.GetFileNameWithoutExtension(relative));
                    await database.UpsertPageAsync(options.DocumentName, options.DocumentVersion, classification.Title, classification.PlainText, librarySourcePath, classification.Kind, classification.Reason, cancellationToken);
                    switch (classification.Kind)
                    {
                        case PageKind.ResourceCatalogue: resourceCatalogues++; break;
                        case PageKind.DocumentFrontMatter: frontMatterPages++; break;
                        case PageKind.SystemPlaceholder: systemPlaceholders++; break;
                        case PageKind.NeedsParserRule: pagesNeedingReview++; break;
                    }
                }
            }

            var v2Manifest = v2Evidence is null
                ? null
                : V2BuildManifestWriter.Create(
                    Path.GetFileName(options.SourceChmPath),
                    contentComplete: htmlFiles.Count == sourceHtmlFileCount,
                    htmlFiles.Count,
                    clausesImported,
                    await v2Evidence.GetSummaryAsync(cancellationToken));
            if (v2Manifest is not null)
                await V2BuildManifestWriter.WriteAsync(stagingRoot, v2Manifest, cancellationToken);

            var manifest = new
            {
                state = v2Manifest?.State ?? "ready",
                importedAtUtc = DateTimeOffset.UtcNow,
                sourceChm = Path.GetFileName(options.SourceChmPath),
                pagesProcessed = htmlFiles.Count,
                clausesImported,
                pagesNeedingReview,
                tablesImported,
                figuresImported
            };
            await File.WriteAllTextAsync(Path.Combine(stagingRoot, "manifest.json"), System.Text.Json.JsonSerializer.Serialize(manifest), new UTF8Encoding(false), cancellationToken);
            // SQLite connection pooling can retain a handle to the WAL files on Windows.
            // Release it before the directory-level atomic promotion.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (v2Manifest is not null && !string.Equals(v2Manifest.State, V2BuildManifestWriter.Ready, StringComparison.Ordinal))
                return new ImportReport(htmlFiles.Count, clausesImported, pagesNeedingReview, resourceCatalogues, frontMatterPages, systemPlaceholders, tablesImported, figuresImported, stagingRoot);
            PromoteStagingLibrary(stagingRoot, libraryRoot);
            return new ImportReport(htmlFiles.Count, clausesImported, pagesNeedingReview, resourceCatalogues, frontMatterPages, systemPlaceholders, tablesImported, figuresImported, libraryRoot);
        }
        catch
        {
            // A partial build is intentionally kept outside the live library for diagnosis/retry.
            throw;
        }
        finally { }
    }

    private static void PromoteStagingLibrary(string stagingRoot, string libraryRoot)
    {
        var parent = Path.GetDirectoryName(libraryRoot) ?? throw new InvalidOperationException("规范库目录无效。");
        Directory.CreateDirectory(parent);
        if (Directory.Exists(libraryRoot))
        {
            var backup = libraryRoot + ".previous-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss");
            Directory.Move(libraryRoot, backup);
        }
        Directory.Move(stagingRoot, libraryRoot);
    }

    private static string FindResumableStagingRoot(string libraryRoot)
    {
        var parent = Path.GetDirectoryName(libraryRoot) ?? throw new InvalidOperationException("规范库目录无效。");
        var prefix = Path.GetFileName(libraryRoot) + ".building-";
        var existing = Directory.Exists(parent)
            ? Directory.EnumerateDirectories(parent, prefix + "*").OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault()
            : null;
        return existing ?? libraryRoot + ".building-" + Guid.NewGuid().ToString("N");
    }

    private static async Task ExtractAsync(string sourceChmPath, string outputDirectory, CancellationToken cancellationToken)
    {
        const string sevenZipPath = @"C:\Program Files\7-Zip\7z.exe";
        if (!File.Exists(sevenZipPath)) throw new FileNotFoundException("未安装 7-Zip，无法导入 CHM。", sevenZipPath);
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = sevenZipPath,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true
            }
        };
        process.StartInfo.ArgumentList.Add("x");
        process.StartInfo.ArgumentList.Add(sourceChmPath);
        process.StartInfo.ArgumentList.Add($"-o{outputDirectory}");
        process.StartInfo.ArgumentList.Add("-y");
        process.Start();
        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var output = await outputTask;
        var error = await errorTask;
        if (process.ExitCode != 0) throw new InvalidDataException($"CHM 解包失败（退出码 {process.ExitCode}）：{error}\n{output}");
    }

    private static string SafeTargetPath(string root, string relativePath)
    {
        var target = Path.GetFullPath(Path.Combine(root, relativePath));
        var rootWithSeparator = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (!target.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("CHM 包含越界路径，已拒绝导入。");
        return target;
    }

    private static async Task<string> ReadChmTextAsync(string path, CancellationToken cancellationToken)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
        var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        var match = Regex.Match(head, "charset\\s*=\\s*['\\\"]?(?<charset>[a-zA-Z0-9_-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (match.Success)
        {
            try { return Encoding.GetEncoding(match.Groups["charset"].Value).GetString(bytes); }
            catch (ArgumentException) { }
        }
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        try { return utf8.GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding("GB18030").GetString(bytes); }
    }
}
