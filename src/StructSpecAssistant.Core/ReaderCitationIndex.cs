using System.Text;
using HtmlAgilityPack;

namespace StructSpecAssistant.Core;

/// <summary>
/// 一条在 reader-cache 连续原文中定位到的条文命中：标准身份键 + 可读显示名 +
/// 条号 + 原始 data-source 路径 + 可定位的实际锚点（不含 rNN- 前缀，
/// 现有连续阅读器 gotoSource 会自动补回页前缀）+ 承载它的缓存文件名 + 角色 + 自然页序。
/// </summary>
public sealed record ReaderHit(
    string StandardKey,
    string StandardName,
    string ClauseNo,
    string SourcePath,
    string Anchor,
    string CacheFileName,
    ReaderSourceRole Role,
    int NaturalOrder);

/// <summary>
/// 从当前库根目录下 reader-cache/*.html 连续原文构建有界、可缓存的只读引用源目录：
/// 规范身份（中文名/编号别名）+ 条号/整节/范围 → 精确的 <see cref="CitationAddress"/>。
///
/// 目录构建时统一解码 HTML 实体（title/book-title/data-source）后再派生标准键、显示名、
/// 源路径与锚点元数据；每个解码后的 data-source 映射到恰好一个 reader-cache 文件
/// （同一标准键出现多个文件时确定性选取字典序最小者）。页面/条文按保守确定性分类器
/// 标记角色（MainText/Commentary/Revision/Contents/Unknown），并保留编译文档的自然页序
/// （data-position）。
///
/// 缓存按 reader-cache 文件路径、长度与最后写入时间失效；文件未变时直接复用
/// 快照，避免每次 AI 回答全量重扫几十 MB HTML。HTML 结构与
/// ContinuousReaderCompiler 输出一致：&lt;title&gt;/.book-title 标识规范，
/// section.source-page[data-source][data-position] 携带原始源路径与页序，
/// 条文元素 id 形如 r{page}-clause-{normalized}。
/// </summary>
public sealed class ReaderCitationIndex
{
    private const string ReaderCacheFolderName = "reader-cache";

    /// <summary>条文 id：可选 rNN- 页前缀 + clause- + 纯数字条号段（连字符分隔）。</summary>
    private static readonly System.Text.RegularExpressions.Regex ClauseIdPattern = new(
        @"^r\d+-clause-(?<no>\d{1,3}(?:-\d{1,3}){1,4})$|^clause-(?<no2>\d{1,3}(?:-\d{1,3}){1,4})$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Compiler 对每个 id 附加的页前缀 r{position}-。</summary>
    private static readonly System.Text.RegularExpressions.Regex PagePrefixPattern = new(
        @"^r\d+-(?<rest>.+)$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private readonly string _readerCacheRoot;
    private readonly LibraryDatabase _database;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ReaderSnapshot? _snapshot;

    /// <summary>由 LibraryDatabase 构造：从库根同级推导 reader-cache 目录。</summary>
    public ReaderCitationIndex(LibraryDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _readerCacheRoot = Path.Combine(database.LibraryRootPath, ReaderCacheFolderName);
    }

    /// <summary>当前索引对应的 reader-cache 目录（测试与诊断用）。</summary>
    public string ReaderCacheRoot => _readerCacheRoot;

    /// <summary>
    /// 把引用携带的标准名称/编号解析为 reader-cache 中匹配的规范文件夹键集合，
    /// 并与用户勾选范围求交。优先用 reader-cache 显示名直接匹配（中文名）；
    /// 名称匹配不到且引用携带编号时，经 Standards/StandardAliases 别名补一次解析。
    /// </summary>
    public async Task<IReadOnlySet<string>> MatchStandardKeysAsync(
        string? standardName,
        string? standardCode,
        IReadOnlySet<string>? selectedStandardKeys,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken);
        var matched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in snapshot.Standards)
        {
            var standard = pair.Value;
            if (standard.MatchNames.Any(name => StandardIdentityMatcher.Matches(standardName, standardCode, name)))
                matched.Add(pair.Key);
        }
        // 中文名直接匹配无结果且引用携带编号：借 Standards/StandardAliases 别名解析出
        // 文件夹键后与索引标准键求交（覆盖 title 不含编号的 reader-cache 文件）。
        if (matched.Count == 0 && !string.IsNullOrWhiteSpace(standardCode))
        {
            var viaMetadata = await _database.ResolveCitationStandardKeysAsync(standardName, standardCode, new HashSet<string>(StringComparer.Ordinal), cancellationToken);
            if (viaMetadata is { Count: > 0 })
            {
                foreach (var key in viaMetadata)
                {
                    if (snapshot.Standards.ContainsKey(key)) matched.Add(key);
                }
            }
        }
        if (selectedStandardKeys is { Count: > 0 })
            matched.IntersectWith(selectedStandardKeys);
        return matched;
    }

    /// <summary>单条精确查找：返回限定标准键范围内条号精确命中的全部命中（按文档自然序）。</summary>
    public async Task<IReadOnlyList<ReaderHit>> FindExactAsync(
        IReadOnlySet<string>? standardKeys,
        string clauseNo,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeClauseNo(clauseNo);
        if (string.IsNullOrEmpty(normalized)) return [];
        var snapshot = await GetSnapshotAsync(cancellationToken);
        var results = new List<ReaderHit>();
        foreach (var pair in snapshot.Standards)
        {
            if (standardKeys is { Count: > 0 } && !standardKeys.Contains(pair.Key)) continue;
            if (pair.Value.ByClause.TryGetValue(normalized, out var hits)) results.AddRange(hits);
        }
        return results;
    }

    /// <summary>整节查找：匹配节前缀本身及其直接子条文（严格前缀，3.4 不得命中 3.40/13.4）。</summary>
    public async Task<IReadOnlyList<ReaderHit>> FindSectionAsync(
        IReadOnlySet<string>? standardKeys,
        string sectionPrefix,
        CancellationToken cancellationToken = default)
    {
        var section = NormalizeClauseNo(sectionPrefix);
        if (string.IsNullOrEmpty(section)) return [];
        var snapshot = await GetSnapshotAsync(cancellationToken);
        var results = new List<ReaderHit>();
        foreach (var pair in snapshot.Standards)
        {
            if (standardKeys is { Count: > 0 } && !standardKeys.Contains(pair.Key)) continue;
            foreach (var clauseEntry in pair.Value.ByClause)
            {
                var clauseNo = clauseEntry.Key;
                if (string.Equals(clauseNo, section, StringComparison.Ordinal) ||
                    clauseNo.StartsWith(section + ".", StringComparison.Ordinal))
                    results.AddRange(clauseEntry.Value);
            }
        }
        return results;
    }

    /// <summary>条文范围查找：按期望编号集合逐条精确匹配（同标准多页命中全部保留）。</summary>
    public async Task<IReadOnlyList<ReaderHit>> FindRangeAsync(
        IReadOnlySet<string>? standardKeys,
        IReadOnlyList<string> clauseNumbers,
        CancellationToken cancellationToken = default)
    {
        if (clauseNumbers is not { Count: > 0 }) return [];
        var expected = clauseNumbers
            .Select(NormalizeClauseNo)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        if (expected.Count == 0) return [];
        var snapshot = await GetSnapshotAsync(cancellationToken);
        var results = new List<ReaderHit>();
        foreach (var pair in snapshot.Standards)
        {
            if (standardKeys is { Count: > 0 } && !standardKeys.Contains(pair.Key)) continue;
            foreach (var clauseNo in expected)
            {
                if (pair.Value.ByClause.TryGetValue(clauseNo, out var hits)) results.AddRange(hits);
            }
        }
        return results;
    }

    // ---- CitationAddress 解析（SPEC 规则 4/5/6：角色优先 + 最低自然页序）----

    /// <summary>
    /// 单条精确解析：返回限定键范围内条号精确命中且按角色优先级（MainText &gt; Commentary
    /// &gt; Unknown &gt; Revision &gt; Contents）与最低自然页序排序的地址列表。
    /// 排序后第一个地址即 SPEC 规则 4 的选择结果。
    /// </summary>
    public async Task<IReadOnlyList<CitationAddress>> ResolveExactAddressAsync(
        IReadOnlySet<string>? standardKeys,
        string clauseNo,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeClauseNo(clauseNo);
        if (string.IsNullOrEmpty(normalized)) return [];
        var snapshot = await GetSnapshotAsync(cancellationToken);
        var results = new List<CitationAddress>();
        foreach (var pair in snapshot.Standards)
        {
            if (standardKeys is { Count: > 0 } && !standardKeys.Contains(pair.Key)) continue;
            if (pair.Value.ByClause.TryGetValue(normalized, out var hits))
                results.AddRange(hits.Select(hit => ToAddress(hit)));
        }
        return OrderByRoleAndOrder(results);
    }

    /// <summary>整节解析：严格节边界（3.4 只匹配 3.4 与 3.4.x，不匹配 3.40/13.4），
    /// 全部命中按角色优先级 + 最低自然页序排序；第一个即节起始入口。</summary>
    public async Task<IReadOnlyList<CitationAddress>> ResolveSectionAddressesAsync(
        IReadOnlySet<string>? standardKeys,
        string sectionPrefix,
        CancellationToken cancellationToken = default)
    {
        var section = NormalizeClauseNo(sectionPrefix);
        if (string.IsNullOrEmpty(section)) return [];
        var snapshot = await GetSnapshotAsync(cancellationToken);
        var results = new List<CitationAddress>();
        foreach (var pair in snapshot.Standards)
        {
            if (standardKeys is { Count: > 0 } && !standardKeys.Contains(pair.Key)) continue;
            foreach (var clauseEntry in pair.Value.ByClause)
            {
                var clauseNo = clauseEntry.Key;
                if (string.Equals(clauseNo, section, StringComparison.Ordinal) ||
                    clauseNo.StartsWith(section + ".", StringComparison.Ordinal))
                    results.AddRange(clauseEntry.Value.Select(hit => ToAddress(hit)));
            }
        }
        return OrderByRoleAndOrder(results);
    }

    /// <summary>条文范围解析：期望编号逐条精确匹配，全部成员地址按角色/自然序排序保留。</summary>
    public async Task<IReadOnlyList<CitationAddress>> ResolveRangeAddressesAsync(
        IReadOnlySet<string>? standardKeys,
        IReadOnlyList<string> clauseNumbers,
        CancellationToken cancellationToken = default)
    {
        if (clauseNumbers is not { Count: > 0 }) return [];
        var expected = clauseNumbers
            .Select(NormalizeClauseNo)
            .Where(value => value.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        if (expected.Count == 0) return [];
        var snapshot = await GetSnapshotAsync(cancellationToken);
        var results = new List<CitationAddress>();
        foreach (var pair in snapshot.Standards)
        {
            if (standardKeys is { Count: > 0 } && !standardKeys.Contains(pair.Key)) continue;
            foreach (var clauseNo in expected)
            {
                if (pair.Value.ByClause.TryGetValue(clauseNo, out var hits))
                    results.AddRange(hits.Select(hit => ToAddress(hit)));
            }
        }
        return OrderByRoleAndOrder(results);
    }

    /// <summary>按 SPEC 规则排序：角色优先级升序，同角色按最低自然页序。</summary>
    private static IReadOnlyList<CitationAddress> OrderByRoleAndOrder(IEnumerable<CitationAddress> addresses) =>
        addresses
            .OrderBy(address => ReaderSourceRoles.Rank(address.SourceRole))
            .ThenBy(address => address.NaturalOrder)
            .ThenBy(address => address.CacheFileName, StringComparer.Ordinal)
            .ToList();

    private static CitationAddress ToAddress(ReaderHit hit) =>
        new(
            hit.StandardKey,
            hit.StandardName,
            hit.ClauseNo,
            hit.CacheFileName,
            hit.SourcePath,
            hit.Anchor,
            hit.Role,
            hit.NaturalOrder,
            CitationState.Resolved,
            $"reader-cache:{hit.CacheFileName}:{ReaderSourceRoles.Describe(hit.Role)}:page-{hit.NaturalOrder}");

    // ---- 快照构建与失效缓存 ----

    private async Task<ReaderSnapshot> GetSnapshotAsync(CancellationToken cancellationToken)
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

    private async Task<ReaderSnapshot> BuildSnapshotAsync(string signature, CancellationToken cancellationToken)
    {
        var standards = new Dictionary<string, ReaderStandard>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(signature)) return new ReaderSnapshot(standards, signature);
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
            // ContinuousReaderCompiler HTML-encodes titles and data-source values，必须先解码
            // 再派生标准键/显示名/源路径/锚点元数据；否则编码后的中文与真实引用身份永不相等。
            var title = DecodeHtml(document.DocumentNode.SelectSingleNode("//title")?.InnerText);
            var bookTitle = DecodeHtml(document.DocumentNode.SelectSingleNode("//h1[contains(@class,'book-title')]")?.InnerText);
            var sections = document.DocumentNode.SelectNodes("//section[contains(@class,'source-page')]");
            if (sections is null || sections.Count == 0) continue;
            // 每份编译文档登记一个标准身份：用其第一个有效 data-source 的键。
            string? documentKey = null;
            var fallbackPosition = 0;
            foreach (var section in sections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourcePath = DecodeHtml(section.GetAttributeValue("data-source", string.Empty));
                if (string.IsNullOrWhiteSpace(sourcePath)) continue;
                var standardKey = StandardIdentity.KeyFromSourcePath(sourcePath);
                if (string.IsNullOrWhiteSpace(standardKey)) continue;
                documentKey = standardKey;
                break;
            }
            if (documentKey is null) continue;
            // 同一标准键的多个缓存文件（重复编译副本）：确定性只登记字典序最小文件，
            // 保证每个解码后的 data-source 映射到恰好一个 reader-cache 文件。
            if (standards.ContainsKey(documentKey)) continue;
            var documentRole = ReaderSourceRoleClassifier.ClassifyDocument(title);
            var standard = new ReaderStandard(documentKey, title, bookTitle, documentRole);
            standards[documentKey] = standard;
            foreach (var section in sections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sourcePath = DecodeHtml(section.GetAttributeValue("data-source", string.Empty));
                if (string.IsNullOrWhiteSpace(sourcePath)) continue;
                if (!string.Equals(
                        StandardIdentity.KeyFromSourcePath(sourcePath),
                        documentKey,
                        StringComparison.Ordinal))
                    continue;
                fallbackPosition++;
                var naturalOrder = TryParsePosition(section.GetAttributeValue("data-position", string.Empty)) ?? fallbackPosition;
                foreach (var node in section.SelectNodes(".//*[@id]") ?? Enumerable.Empty<HtmlNode>())
                {
                    var id = node.GetAttributeValue("id", string.Empty).Trim();
                    var match = ClauseIdPattern.Match(id);
                    if (!match.Success) continue;
                    var clauseNo = (match.Groups["no"].Success ? match.Groups["no"] : match.Groups["no2"]).Value.Replace('-', '.');
                    var prefixMatch = PagePrefixPattern.Match(id);
                    var anchor = prefixMatch.Success ? prefixMatch.Groups["rest"].Value : id;
                    var elementRole = ReaderSourceRoleClassifier.ClassifyElement(documentRole, node.InnerText);
                    if (!standard.ByClause.TryGetValue(clauseNo, out var hits))
                    {
                        hits = [];
                        standard.ByClause[clauseNo] = hits;
                    }
                    hits.Add(new ReaderHit(
                        documentKey,
                        standard.DisplayName,
                        clauseNo,
                        sourcePath,
                        anchor,
                        Path.GetFileName(file),
                        elementRole,
                        naturalOrder));
                }
            }
        }
        return new ReaderSnapshot(standards, signature);
    }

    private static int? TryParsePosition(string value) =>
        int.TryParse(
            value,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out var position)
            ? position
            : null;

    private static string DecodeHtml(string? value) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty : HtmlEntity.DeEntitize(value).Trim();

    private static string NormalizeClauseNo(string value) => string.Concat((value ?? string.Empty)
        .Replace("．", ".", StringComparison.Ordinal)
        .Where(character => !char.IsWhiteSpace(character)))
        .TrimEnd('款');

    private sealed record ReaderSnapshot(
        IReadOnlyDictionary<string, ReaderStandard> Standards,
        string Signature);

    private sealed class ReaderStandard
    {
        public ReaderStandard(string key, string title, string bookTitle, ReaderSourceRole role)
        {
            Key = key;
            var names = new List<string>(2);
            if (!string.IsNullOrWhiteSpace(title)) names.Add(title);
            var cleanBookTitle = StripBookTitleSuffix(bookTitle);
            if (!string.IsNullOrWhiteSpace(cleanBookTitle) && !names.Contains(cleanBookTitle, StringComparer.Ordinal))
                names.Add(cleanBookTitle);
            MatchNames = names;
            DisplayName = names.Count > 0 ? names[0] : key;
            DocumentRole = role;
            ByClause = new Dictionary<string, List<ReaderHit>>(StringComparer.Ordinal);
        }

        public string Key { get; }
        public string DisplayName { get; }
        public IReadOnlyList<string> MatchNames { get; }
        public ReaderSourceRole DocumentRole { get; }
        public Dictionary<string, List<ReaderHit>> ByClause { get; }
    }

    /// <summary>book-title 形如「{规范名} · 连续原文」，取「·」前的规范名。</summary>
    private static string StripBookTitleSuffix(string value)
    {
        var index = value.IndexOf('·');
        return (index > 0 ? value[..index] : value).Trim();
    }
}

/// <summary>
/// 保守确定性来源角色分类器（SPEC：正常规范正文为 MainText；名称/路径/标题含修订、
/// 目录或明显解释/修订导向的为非 MainText；不确定用 Unknown，绝不假装 MainText）。
/// </summary>
public static class ReaderSourceRoleClassifier
{
    private static readonly string[] RevisionMarkers =
        ["修订", "局部修订", "征求意见", "送审", "草案", "勘误", "amendment", "solicitation", "revision"];

    private static readonly string[] ContentsMarkers =
        ["目录", "总目录", "catalog", "contents"];

    private static readonly string[] CommentaryMarkers =
        ["附条文说明", "条文说明"];

    /// <summary>正文命令式强信号：条文正文常见的强制/规定句式（仅用于在附条文说明
    /// 文档中把混排的正文条文与说明条文区分开，避免把正文误当 Commentary）。</summary>
    private static readonly string[] NormativeMarkers =
        ["应符合下列规定", "应符合", "应满足", "必须符合", "必须满足", "不应", "不得", "应按下列", "采用下列", "应遵守"];

    /// <summary>文档级分类：基于解码后的 title（含 [附条文说明] 装饰）。</summary>
    public static ReaderSourceRole ClassifyDocument(string decodedTitle)
    {
        if (ContainsAny(decodedTitle, RevisionMarkers)) return ReaderSourceRole.Revision;
        if (ContainsAny(decodedTitle, ContentsMarkers)) return ReaderSourceRole.Contents;
        if (ContainsAny(decodedTitle, CommentaryMarkers)) return ReaderSourceRole.Commentary;
        return ReaderSourceRole.MainText;
    }

    /// <summary>
    /// 元素级分类：仅当文档为 Commentary（[附条文说明] 文档混排正文与说明）且条文文本
    /// 带正文命令式强信号时才升级为 MainText；其余情况保守沿用文档角色，不确定不升级。
    /// </summary>
    public static ReaderSourceRole ClassifyElement(ReaderSourceRole documentRole, string elementText)
    {
        if (documentRole == ReaderSourceRole.Commentary &&
            !string.IsNullOrWhiteSpace(elementText) &&
            ContainsAny(elementText, NormativeMarkers))
            return ReaderSourceRole.MainText;
        return documentRole;
    }

    private static bool ContainsAny(string value, IReadOnlyList<string> markers)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (var marker in markers)
        {
            if (value.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
