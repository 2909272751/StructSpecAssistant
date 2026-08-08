using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

/// <summary>
/// 对无法字面解析的稳定 NORM_REF 引用做有界本地反向查找，把原本停留在
/// 待核实(Pending)的引用升级为带真实 SourcePath/Anchor 的“可能对应”候选。
///
/// 反查分两级，全部只产出 Possible，绝不升级为 Resolved：
///   1. 确定性修复：歧义后缀条号（6.2.13-2 → 基础子句 6.2.13）与缺失父章节的
///      严格子子句（11.7 → 11.7.x）。这些是机械规则，命中即给候选。
///   2. 语义/FTS 兜底：用引用的标准名 + 条号 + 附近声明文本搜索本地库，
///      并尽早限制在用户已勾选规范内，每个未解析引用最多返回三个候选。
///
/// 聚合/歧义来源（如“新规范CHM20230416”）不会被静默归因到某个具体标准：
/// 反查候选始终受 selectedStandards 过滤，且状态永远停在 Possible。
/// </summary>
public sealed class CitationRepairService(LibraryDatabase database)
{
    /// <summary>每个未解析引用最多产出的候选数（需求限制）。</summary>
    public const int MaxCandidatesPerCitation = 3;

    private static readonly Regex AmbiguousSuffixPattern = new(
        @"^(?<base>\d{1,3}(?:\.\d{1,3}){1,4})-\d{1,3}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SectionPrefixPattern = new(
        @"^\d{1,3}(?:\.\d{1,3}){1,4}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 对输入引用集合逐条反查：只有精确单条、当前为 Pending 且原文是稳定
    /// NORM_REF 的引用会被处理；其余（Resolved/Possible、整节/范围、普通文本
    /// 引用、无条号）原样保留，不被改动或升级。
    /// </summary>
    public async Task<IReadOnlyList<CitationResolution>> RepairAsync(
        IReadOnlyList<CitationResolution> resolutions,
        string sourceText,
        IReadOnlySet<string> selectedStandards,
        CancellationToken cancellationToken = default)
    {
        if (resolutions.Count == 0) return resolutions;
        var repaired = new List<CitationResolution>(resolutions.Count);
        // 每次反查操作内缓存身份解析结果，避免对同一引用重复扫描数据库。
        var identityCache = new Dictionary<string, IReadOnlySet<string>?>(StringComparer.Ordinal);
        foreach (var resolution in resolutions)
            repaired.Add(await RepairOneAsync(resolution, sourceText, selectedStandards, identityCache, cancellationToken));
        return repaired;
    }

    private async Task<CitationResolution> RepairOneAsync(
        CitationResolution resolution,
        string sourceText,
        IReadOnlySet<string> selectedStandards,
        IDictionary<string, IReadOnlySet<string>?> identityCache,
        CancellationToken cancellationToken)
    {
        var citationRef = resolution.Ref;
        if (resolution.State != CitationState.Pending ||
            citationRef.Granularity != CitationGranularity.ExactClause ||
            string.IsNullOrWhiteSpace(citationRef.ClauseNo) ||
            !IsStableNormRef(citationRef.Raw))
            return resolution;

        // 限定身份时先解析身份键（与勾选范围求交）；无匹配则无任何本地候选可反查。
        var hasStandardQualifier =
            !string.IsNullOrWhiteSpace(citationRef.StandardName) ||
            !string.IsNullOrWhiteSpace(citationRef.StandardCode);
        IReadOnlySet<string>? scope;
        if (hasStandardQualifier)
        {
            var identityKeys = await ResolveIdentityKeysCachedAsync(citationRef, selectedStandards, identityCache, cancellationToken);
            if (identityKeys is { Count: 0 })
                return resolution; // 限定身份无匹配：保持待核实，不暴露跨书候选。
            scope = identityKeys;
        }
        else
        {
            scope = selectedStandards.Count > 0 ? selectedStandards : null;
        }

        var candidates = new List<CitationCandidate>();

        // 1) 确定性：歧义后缀 → 基础子句（6.2.13-2 → 6.2.13）。
        var baseClause = StripAmbiguousSuffix(citationRef.ClauseNo);
        if (baseClause is not null)
            await AddClauseCandidatesAsync(candidates, citationRef, baseClause, scope, cancellationToken);

        // 2) 确定性：缺失父章节 → 严格子子句（11.7 → 11.7.x）。
        if (candidates.Count == 0 && SectionPrefixPattern.IsMatch(citationRef.ClauseNo.Trim()))
            await AddSectionChildrenAsync(candidates, citationRef, citationRef.ClauseNo.Trim(), scope, cancellationToken);

        // 3) 语义/FTS 兜底：条号 + 附近声明文本，限定在解析身份键（或勾选范围）内。
        if (candidates.Count == 0)
            await AddSemanticCandidatesAsync(
                candidates, citationRef, ExtractNearbyText(sourceText, citationRef.Raw), scope, cancellationToken);

        if (candidates.Count == 0)
            return resolution; // 无可靠本地候选，保留待核实。

        // 有候选即为 Possible，且始终不带伪造的精确导航入口（入口在 HTML 里指向候选）。
        return resolution with
        {
            State = CitationState.Possible,
            SourcePath = null,
            Anchor = null,
            Candidates = candidates
        };
    }

    /// <summary>反查候选需携带真实 SourcePath/Anchor，且保持“可能对应”警告状态。</summary>
    private static CitationCandidate ToCandidate(SearchResult result) =>
        new(result.StandardName, result.ClauseNo, result.SourcePath, result.Anchor, result.Score, result.ContentKind);

    private static void AddCandidate(List<CitationCandidate> candidates, CitationCandidate candidate)
    {
        if (candidates.Count >= MaxCandidatesPerCitation) return;
        if (candidates.Any(item =>
                string.Equals(item.SourcePath, candidate.SourcePath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.Anchor, candidate.Anchor, StringComparison.Ordinal)))
            return;
        candidates.Add(candidate);
    }

    private async Task AddClauseCandidatesAsync(
        List<CitationCandidate> candidates,
        CitationRef citationRef,
        string clauseNo,
        IReadOnlySet<string>? scope,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SearchResult> hits;
        try
        {
            hits = await database.GetClauseCandidatesAsync(
                clauseNo, scope is { Count: > 0 } ? scope : null, null, cancellationToken);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return; // 旧库/导入中库降级为无候选，不阻断其余引用。
        }
        foreach (var hit in hits.Where(item => item.ContentKind == "Clause" &&
                     StandardIdentityMatcher.Matches(citationRef.StandardName, citationRef.StandardCode, item.StandardName)))
            AddCandidate(candidates, ToCandidate(hit));
    }

    private async Task AddSectionChildrenAsync(
        List<CitationCandidate> candidates,
        CitationRef citationRef,
        string section,
        IReadOnlySet<string>? scope,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<SearchResult> hits;
        try
        {
            hits = await database.GetSectionCandidatesAsync(
                section, scope is { Count: > 0 } ? scope : null, null, cancellationToken);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return;
        }
        // 只取严格子子句（11.7.x），不含父节本身，避免把不存在的父章节伪装成命中。
        foreach (var hit in hits.Where(item =>
                     item.ContentKind == "Clause" &&
                     StandardIdentityMatcher.Matches(citationRef.StandardName, citationRef.StandardCode, item.StandardName) &&
                     !string.Equals(item.ClauseNo, section, StringComparison.Ordinal) &&
                     item.ClauseNo.StartsWith(section + ".", StringComparison.Ordinal)))
            AddCandidate(candidates, ToCandidate(hit));
    }

    private async Task AddSemanticCandidatesAsync(
        List<CitationCandidate> candidates,
        CitationRef citationRef,
        string nearbyText,
        IReadOnlySet<string>? scope,
        CancellationToken cancellationToken)
    {
        var query = BuildRepairQuery(citationRef, nearbyText);
        if (string.IsNullOrWhiteSpace(query)) return;
        IReadOnlyList<SearchResult> results;
        try
        {
            // 复用现有全文/语义检索，并在数据库层尽早按身份键（或勾选范围）过滤。
            results = await database.SearchForQuestionAsync(
                query,
                MaxCandidatesPerCitation,
                scope is { Count: > 0 } ? scope : null,
                cancellationToken);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return;
        }
        var prioritized = results.Where(item => item.ContentKind == "Clause" &&
                StandardIdentityMatcher.Matches(citationRef.StandardName, citationRef.StandardCode, item.StandardName))
            .OrderByDescending(item => item.Score).ToList();
        foreach (var hit in prioritized)
            AddCandidate(candidates, ToCandidate(hit));
    }

    /// <summary>
    /// 通过 LibraryDatabase 把引用名称/编号解析为具体规范文件夹键（与勾选范围求交），
    /// 并按本次反查操作缓存结果。限定身份无匹配时返回空集合。
    /// </summary>
    private async Task<IReadOnlySet<string>?> ResolveIdentityKeysCachedAsync(
        CitationRef citationRef,
        IReadOnlySet<string> selectedStandards,
        IDictionary<string, IReadOnlySet<string>?> cache,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"{citationRef.StandardName ?? string.Empty}\u0001{citationRef.StandardCode ?? string.Empty}";
        if (cache.TryGetValue(cacheKey, out var cached)) return cached;
        var resolved = await database.ResolveCitationStandardKeysAsync(
            citationRef.StandardName,
            citationRef.StandardCode,
            selectedStandards,
            cancellationToken);
        cache[cacheKey] = resolved;
        return resolved;
    }

    /// <summary>歧义后缀条号（6.2.13-2）剥离出基础子句 6.2.13；无后缀返回 null。</summary>
    private static string? StripAmbiguousSuffix(string clauseNo)
    {
        var match = AmbiguousSuffixPattern.Match(clauseNo.Trim());
        return match.Success ? match.Groups["base"].Value : null;
    }

    /// <summary>仅处理稳定协议标记 [[NORM_REF|…]]，不对普通文本引用做反查。</summary>
    private static bool IsStableNormRef(string? raw) =>
        raw is not null && raw.StartsWith("[[NORM_REF", StringComparison.OrdinalIgnoreCase);

    /// <summary>取引用标记附近的一段声明文本作为反查上下文（前后各一段，总长受限）。
    /// 引用标记整体替换为空格，避免把标准名/条号当作全文词条造成泛命中。</summary>
    private static string ExtractNearbyText(string sourceText, string raw)
    {
        if (string.IsNullOrWhiteSpace(sourceText) || string.IsNullOrWhiteSpace(raw)) return string.Empty;
        var index = sourceText.IndexOf(raw, StringComparison.Ordinal);
        if (index < 0) return string.Empty;
        var start = Math.Max(0, index - 40);
        var length = Math.Min(sourceText.Length - start, raw.Length + 120);
        var fragment = sourceText.Substring(start, length);
        return Regex.Replace(fragment, @"\[\[.*?\]\]", " ").Trim();
    }

    /// <summary>拼接条号 + 附近声明文本为检索串；标准名不进入词条（由数据库层按所选规范过滤），
    /// 并截断到安全长度。</summary>
    private static string BuildRepairQuery(CitationRef citationRef, string nearbyText)
    {
        var parts = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(citationRef.ClauseNo))
            parts.Add(citationRef.ClauseNo.Trim());
        if (!string.IsNullOrWhiteSpace(nearbyText))
            parts.Add(nearbyText.Trim());
        var query = string.Join(" ", parts);
        return query.Length > 240 ? query[..240] : query;
    }
}
