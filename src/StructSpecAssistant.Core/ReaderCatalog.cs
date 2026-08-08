using System.Text;
using HtmlAgilityPack;

namespace StructSpecAssistant.Core;

/// <summary>
/// 一本已编译进 reader-cache 的连续原文文档：标准键 + 真实显示名 + 原始
/// SourcePath 集合 + 页数（source-page 数）+ 缓存文件名。
/// </summary>
public sealed record ReaderDocument(
    string Key,
    string Name,
    IReadOnlyList<string> SourcePaths,
    int PageCount,
    string CacheFileName)
{
    /// <summary>第一个 source page 的原始路径，作为打开与定位的默认起点。</summary>
    public string FirstSourcePath => SourcePaths.Count > 0 ? SourcePaths[0] : string.Empty;
}

/// <summary>
/// 正式阅读规范目录：把 <see cref="ReaderCacheRoot"/>（libraryRoot/reader-cache/*.html）
/// 下已编译好的连续原文登记为可打开、可定位的 ReaderCatalog 文档，不再只是视觉缓存。
///
/// 每本书的标准键 = StandardIdentity.KeyFromSourcePath(data-source)（第一层文件夹键），
/// 显示名取自真实 reader title/book-title，页数为 source-page 数量，缓存文件名即 html
/// 文件名；直接打开这些现存缓存必须沿用 reader.local 映射与 window.gotoSource 协议，
/// 不重编译、不依赖 SQLite 页面记录。
///
/// 缓存按 reader-cache 文件路径、长度与最后写入时间失效；文件未变时复用快照，
/// 避免每次加载全量重扫几十 MB HTML。HTML 结构与 ContinuousReaderCompiler 输出一致：
/// &lt;title&gt;/.book-title 标识规范，section.source-page[data-source] 携带原始源路径。
/// </summary>
public sealed class ReaderCatalog
{
    private const string ReaderCacheFolderName = "reader-cache";

    private readonly string _readerCacheRoot;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private CatalogSnapshot? _snapshot;

    /// <summary>直接指定 reader-cache 目录（测试与显式路径场景）。</summary>
    public ReaderCatalog(string readerCacheRoot)
    {
        if (string.IsNullOrWhiteSpace(readerCacheRoot))
            throw new ArgumentException("reader-cache 目录不能为空。", nameof(readerCacheRoot));
        _readerCacheRoot = Path.GetFullPath(readerCacheRoot);
    }

    /// <summary>由 LibraryDatabase 构造：从库根同级推导 libraryRoot/reader-cache 目录。</summary>
    public ReaderCatalog(LibraryDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _readerCacheRoot = Path.GetFullPath(Path.Combine(database.LibraryRootPath, ReaderCacheFolderName));
    }

    /// <summary>当前目录对应的 reader-cache 路径（测试与诊断用）。</summary>
    public string ReaderCacheRoot => _readerCacheRoot;

    /// <summary>目录内全部文档（按显示名排序，标准键唯一）。</summary>
    public async Task<IReadOnlyList<ReaderDocument>> GetDocumentsAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken);
        return snapshot.Documents.Values
            .OrderBy(document => document.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>按标准键（sourcePath 第一层文件夹键）直接查目录；不存在返回 null。</summary>
    public async Task<ReaderDocument?> FindByKeyAsync(string standardKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(standardKey)) return null;
        var snapshot = await GetSnapshotAsync(cancellationToken);
        return snapshot.Documents.TryGetValue(standardKey, out var document) ? document : null;
    }

    // ---- 快照构建与失效缓存 ----

    private async Task<CatalogSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var signature = ComputeSignature();
        if (_snapshot is not null && string.Equals(_snapshot.Signature, signature, StringComparison.Ordinal))
            return _snapshot;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // 双检：等待期间其他调用可能已完成重建。
            signature = ComputeSignature();
            if (_snapshot is not null && string.Equals(_snapshot.Signature, signature, StringComparison.Ordinal))
                return _snapshot;
            _snapshot = await BuildSnapshotAsync(signature, cancellationToken);
            return _snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>失效键：reader-cache 下每个 html 文件的路径、长度与最后写入时间。</summary>
    private string ComputeSignature()
    {
        if (!Directory.Exists(_readerCacheRoot)) return string.Empty;
        var builder = new StringBuilder();
        foreach (var file in Directory.EnumerateFiles(_readerCacheRoot, "*.html", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            try
            {
                var info = new FileInfo(file);
                builder.Append(info.FullName).Append('|')
                    .Append(info.Length).Append('|')
                    .Append(info.LastWriteTimeUtc.Ticks).Append(';');
            }
            catch (IOException)
            {
                // 文件被占用/瞬断：以当前可见状态为准，跳过该文件签名。
            }
        }
        return builder.ToString();
    }

    private async Task<CatalogSnapshot> BuildSnapshotAsync(string signature, CancellationToken cancellationToken)
    {
        var documents = new Dictionary<string, ReaderDocument>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(signature)) return new CatalogSnapshot(documents, signature);
        foreach (var file in Directory.EnumerateFiles(_readerCacheRoot, "*.html", SearchOption.TopDirectoryOnly)
                     .OrderBy(path => path, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string html;
            try
            {
                html = await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken);
            }
            catch (IOException)
            {
                continue; // 单个文件读取失败不影响其余规范。
            }
            var document = new HtmlDocument();
            document.LoadHtml(html);
            // ContinuousReaderCompiler HTML-encodes titles and data-source values.
            // HtmlAgilityPack preserves numeric entities in InnerText/attribute values,
            // so decode them before deriving the identity key. Otherwise a citation's
            // real Chinese source folder can never equal this catalog key.
            var title = DecodeHtml(document.DocumentNode.SelectSingleNode("//title")?.InnerText);
            var bookTitle = DecodeHtml(document.DocumentNode.SelectSingleNode("//h1[contains(@class,'book-title')]")?.InnerText);
            var sections = document.DocumentNode.SelectNodes("//section[contains(@class,'source-page')]");
            if (sections is null || sections.Count == 0) continue;
            var sources = new List<string>();
            foreach (var section in sections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourcePath = DecodeHtml(section.GetAttributeValue("data-source", string.Empty));
                if (string.IsNullOrWhiteSpace(sourcePath)) continue;
                var normalized = sourcePath.Replace('\\', '/').TrimStart('/');
                if (!sources.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                    sources.Add(normalized);
            }
            if (sources.Count == 0) continue;
            var standardKey = StandardIdentity.KeyFromSourcePath(sources[0]);
            if (string.IsNullOrWhiteSpace(standardKey)) continue;
            if (documents.TryGetValue(standardKey, out var existing))
            {
                // 同一键多文件（理论罕见）：合并路径、累计页数，保留首个文件名与显示名。
                var merged = new List<string>(existing.SourcePaths);
                foreach (var source in sources)
                {
                    if (!merged.Contains(source, StringComparer.OrdinalIgnoreCase)) merged.Add(source);
                }
                documents[standardKey] = existing with
                {
                    SourcePaths = merged,
                    PageCount = existing.PageCount + sections.Count
                };
            }
            else
            {
                documents[standardKey] = new ReaderDocument(
                    standardKey,
                    ChooseDisplayName(title, bookTitle),
                    sources,
                    sections.Count,
                    Path.GetFileName(file));
            }
        }
        return new CatalogSnapshot(documents, signature);
    }

    /// <summary>显示名优先取真实 title，其次 book-title「·」前的规范名。</summary>
    private static string ChooseDisplayName(string title, string bookTitle)
    {
        if (!string.IsNullOrWhiteSpace(title)) return title;
        var cleanBookTitle = StripBookTitleSuffix(bookTitle);
        return string.IsNullOrWhiteSpace(cleanBookTitle) ? "未命名规范" : cleanBookTitle;
    }

    /// <summary>book-title 形如「{规范名} · 连续原文」，取「·」前的规范名。</summary>
    private static string StripBookTitleSuffix(string value)
    {
        var index = value.IndexOf('·');
        return (index > 0 ? value[..index] : value).Trim();
    }

    private static string DecodeHtml(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : HtmlEntity.DeEntitize(value).Trim();

    private sealed record CatalogSnapshot(
        IReadOnlyDictionary<string, ReaderDocument> Documents,
        string Signature);
}
