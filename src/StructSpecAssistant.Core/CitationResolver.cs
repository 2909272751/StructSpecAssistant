using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

/// <summary>
/// 把解析出的 AI 引用逐条映射到本地 V2 库的精确 SourcePath + Anchor，产出三态：
/// 已定位（精确标准 + 条号命中）、可能对应（有候选但标准/条号模糊）、待核实（无候选或越范围）。
/// 严格遵守已勾选规范范围，绝不跨范围自动升级为已定位。
///
/// 解析以只读 reader source 目录（libraryRoot/reader-cache/*.html，见
/// <see cref="ReaderCitationIndex"/>）为主路径：标准身份键一旦唯一确定，只在该键的
/// source 目录条目内解析条号/整节/范围，产出携带精确缓存文件名与锚点的
/// <see cref="CitationAddress"/>；source 目录无命中时才回退结构化 SQLite Clauses
/// （旧库/导入中库兼容路径，不产出地址）。
/// </summary>
public sealed class CitationResolver(LibraryDatabase database)
{
    /// <summary>连续原文索引：reader source 目录（解码、角色分类、自然页序、严格身份键）。</summary>
    private readonly Lazy<ReaderCitationIndex> _readerIndex = new(() => new ReaderCitationIndex(database));

    /// <summary>解析一段 AI 输出中的全部引用并判定三态。</summary>
    public async Task<IReadOnlyList<CitationResolution>> ResolveAsync(
        IReadOnlyList<CitationRef> refs,
        IReadOnlySet<string> selectedStandards,
        CancellationToken cancellationToken = default,
        SourceRoleFilter? sourceRoleFilter = null)
    {
        if (refs.Count == 0) return [];
        var resolutions = new List<CitationResolution>(refs.Count);
        // 每次解析操作内缓存身份解析结果，避免对同一引用重复扫描数据库。
        var identityCache = new Dictionary<string, IReadOnlySet<string>?>(StringComparer.Ordinal);
        foreach (var citationRef in refs)
            resolutions.Add(await ResolveOneAsync(citationRef, selectedStandards, sourceRoleFilter, identityCache, cancellationToken));
        return resolutions;
    }

    /// <summary>解析一段文本（先提取引用再判定三态）。</summary>
    public async Task<CitationParseResult> ResolveTextAsync(
        string text,
        IReadOnlySet<string> selectedStandards,
        CancellationToken cancellationToken = default,
        SourceRoleFilter? sourceRoleFilter = null)
    {
        var refs = CitationProtocolParser.ParseDistinct(text);
        var resolutions = await ResolveAsync(refs, selectedStandards, cancellationToken, sourceRoleFilter);
        return new CitationParseResult(refs, resolutions);
    }

    private async Task<CitationResolution> ResolveOneAsync(
        CitationRef citationRef,
        IReadOnlySet<string> selectedStandards,
        SourceRoleFilter? sourceRoleFilter,
        IDictionary<string, IReadOnlySet<string>?> identityCache,
        CancellationToken cancellationToken)
    {
        // 无条号无法定位，直接待核实。
        if (string.IsNullOrWhiteSpace(citationRef.ClauseNo))
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);

        // 整节 / 条文范围走各自解析路径；普通单条保持旧协议不变。
        if (citationRef.Granularity == CitationGranularity.WholeSection)
            return await ResolveWholeSectionAsync(citationRef, selectedStandards, sourceRoleFilter, identityCache, cancellationToken);
        if (citationRef.Granularity == CitationGranularity.ClauseRange)
            return await ResolveClauseRangeAsync(citationRef, selectedStandards, sourceRoleFilter, identityCache, cancellationToken);

        // 引用明确要求条文说明时允许并优先 Explanation；否则保持默认（只允许 Normative）。
        var preferExplanation = ExplicitlyRequestsExplanation(citationRef);
        var filter = sourceRoleFilter ?? SourceRoleFilter.Default;
        if (preferExplanation) filter = filter with { IncludeExplanation = true };

        // 限定身份（名称/编号）时，先经 Standards + StandardAliases 解析出具体规范文件夹键，
        // 再与用户勾选范围求交；身份无匹配则保持待核实且不暴露任何跨书候选。
        var hasStandardQualifier =
            !string.IsNullOrWhiteSpace(citationRef.StandardName) ||
            !string.IsNullOrWhiteSpace(citationRef.StandardCode);

        IReadOnlySet<string>? queryScope;
        if (hasStandardQualifier)
        {
            var identityKeys = await ResolveIdentityKeysCachedAsync(citationRef, selectedStandards, identityCache, cancellationToken);
            if (identityKeys is { Count: 0 })
            {
                // 结构化库无法解析该标准身份（Clauses 缺条文或元数据缺失）：
                // 由 reader source 目录显示名/别名独立判定身份；无命中即待核实。
                return await ResolveExactViaReaderIdentityAsync(citationRef, selectedStandards, identityCache, cancellationToken);
            }
            queryScope = identityKeys;
        }
        else
        {
            queryScope = selectedStandards.Count > 0 ? selectedStandards : null;
        }

        // reader source 目录优先（SPEC 规则 3：键选定后只查该键的 source 目录条目）。
        var viaReader = await ResolveExactFromReaderAsync(citationRef, queryScope, hasStandardQualifier, cancellationToken);
        if (viaReader is not null) return viaReader;

        IReadOnlyList<SearchResult> hits;
        try
        {
            // 精确条文候选查询：只查已解析身份键（或未限定时的勾选范围），同规范/条号全部候选
            // （不做全文 Top-N 截断），引用解析优先使用。
            hits = await database.GetClauseCandidatesAsync(
                citationRef.ClauseNo,
                queryScope,
                filter,
                cancellationToken);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // 旧库/导入中库可降级为待核实，不阻断其余引用。
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        }

        // 只考虑条号精确命中的条文候选。
        // 来源角色优先于全文搜索 Score：普通引用正文优先（附条文说明降级），
        // 引用明确要求条文说明时反转优先级。Score 仅在相同来源类型内排序。
        var exactClauses = hits
            .Where(item => item.ContentKind == "Clause" &&
                           string.Equals(Normalize(item.ClauseNo), Normalize(citationRef.ClauseNo), StringComparison.Ordinal))
            .OrderBy(item => item.SourceRole == (preferExplanation ? SourceRole.Explanation : SourceRole.Normative) ? 0 : 1)
            .ThenByDescending(item => item.Score)
            .ToList();

        if (exactClauses.Count == 0)
        {
            // 结构化 Clauses 无精确命中且 reader source 目录已无命中：待核实，
            // 匹配必须同时满足规范身份与条号，绝不跨书按同号猜测。
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        }

        if (hasStandardQualifier)
        {
            // 身份解析命中多个标准（限定词过宽等）时不得伪装成已定位，仅保留候选。
            if (exactClauses.Select(item => item.StandardName).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                return new CitationResolution(
                    citationRef,
                    CitationState.Possible,
                    null,
                    null,
                    exactClauses.Select(ToCandidate).ToList());
            var best = exactClauses[0];
            return new CitationResolution(
                citationRef,
                CitationState.Resolved,
                best.SourcePath,
                best.Anchor,
                exactClauses.Select(ToCandidate).ToList());
        }

        // 无标准限定：条号精确命中但不跨范围自动升级为已定位，仅产候选（可能对应）。
        var possible = exactClauses.Select(ToCandidate).ToList();
        return new CitationResolution(
            citationRef,
            possible.Count > 0 ? CitationState.Possible : CitationState.Pending,
            null,
            null,
            possible);
    }

    /// <summary>整节解析：同一规范身份下有两个及以上严格前缀子条文即可定位为整节，
    /// 不预设连续编号无缺口；SourcePath/Anchor 取第一条，Candidates 为全部命中按条号自然顺序。</summary>
    private async Task<CitationResolution> ResolveWholeSectionAsync(
        CitationRef citationRef,
        IReadOnlySet<string> selectedStandards,
        SourceRoleFilter? sourceRoleFilter,
        IDictionary<string, IReadOnlySet<string>?> identityCache,
        CancellationToken cancellationToken)
    {
        var section = citationRef.ClauseNo?.Trim() ?? string.Empty;
        if (!IsValidNumberedLocation(section))
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        var preferExplanation = ExplicitlyRequestsExplanation(citationRef);
        var filter = sourceRoleFilter ?? SourceRoleFilter.Default;
        if (preferExplanation) filter = filter with { IncludeExplanation = true };

        // 限定身份时先解析身份键；结构化库无法解析时由 reader source 目录独立判定身份。
        var hasStandardQualifier =
            !string.IsNullOrWhiteSpace(citationRef.StandardName) ||
            !string.IsNullOrWhiteSpace(citationRef.StandardCode);
        IReadOnlySet<string>? queryScope;
        if (hasStandardQualifier)
        {
            var identityKeys = await ResolveIdentityKeysCachedAsync(citationRef, selectedStandards, identityCache, cancellationToken);
            if (identityKeys is { Count: 0 })
                return await ResolveWholeSectionViaReaderIdentityAsync(citationRef, selectedStandards, identityCache, cancellationToken);
            queryScope = identityKeys;
        }
        else
        {
            queryScope = selectedStandards.Count > 0 ? selectedStandards : null;
        }

        // reader source 目录优先（严格节边界在索引层完成）。
        var viaReader = await ResolveWholeSectionFromReaderAsync(citationRef, queryScope, hasStandardQualifier, cancellationToken);
        if (viaReader is not null) return viaReader;

        IReadOnlyList<SearchResult> hits;
        try
        {
            hits = await database.GetSectionCandidatesAsync(
                section,
                queryScope,
                filter,
                cancellationToken);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        }

        var (matched, ambiguous) = await MatchStandardIdentityAsync(hits, citationRef, selectedStandards, identityCache, cancellationToken);
        if (matched.Count == 0)
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        var ordered = OrderByClauseNo(matched);
        // 同标准身份下两个及以上严格前缀子条文才可定位为整节；少于两个或标准身份歧义只能给候选。
        if (matched.Count >= 2 && !ambiguous)
        {
            var first = ordered[0];
            return new CitationResolution(
                citationRef,
                CitationState.Resolved,
                first.SourcePath,
                first.Anchor,
                ordered.Select(ToCandidate).ToList());
        }
        return new CitationResolution(
            citationRef,
            CitationState.Possible,
            null,
            null,
            ordered.Select(ToCandidate).ToList());
    }

    /// <summary>条文范围解析：端点同层级、顺序合法且可安全展开时逐条核对；
    /// 完整范围且标准身份唯一 → Resolved；部分命中或身份歧义 → Possible；无法展开/无候选 → Pending。</summary>
    private async Task<CitationResolution> ResolveClauseRangeAsync(
        CitationRef citationRef,
        IReadOnlySet<string> selectedStandards,
        SourceRoleFilter? sourceRoleFilter,
        IDictionary<string, IReadOnlySet<string>?> identityCache,
        CancellationToken cancellationToken)
    {
        var expected = TryExpandRange(citationRef.ClauseNo);
        if (expected is null)
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        var preferExplanation = ExplicitlyRequestsExplanation(citationRef);
        var filter = sourceRoleFilter ?? SourceRoleFilter.Default;
        if (preferExplanation) filter = filter with { IncludeExplanation = true };

        // 限定身份时先解析身份键；结构化库无法解析时由 reader source 目录独立判定身份。
        var hasStandardQualifier =
            !string.IsNullOrWhiteSpace(citationRef.StandardName) ||
            !string.IsNullOrWhiteSpace(citationRef.StandardCode);
        IReadOnlySet<string>? queryScope;
        if (hasStandardQualifier)
        {
            var identityKeys = await ResolveIdentityKeysCachedAsync(citationRef, selectedStandards, identityCache, cancellationToken);
            if (identityKeys is { Count: 0 })
                return await ResolveClauseRangeViaReaderIdentityAsync(citationRef, selectedStandards, identityCache, cancellationToken);
            queryScope = identityKeys;
        }
        else
        {
            queryScope = selectedStandards.Count > 0 ? selectedStandards : null;
        }

        // reader source 目录优先：全部成员必须在同一标准内，链接目标为范围起点。
        var viaReader = await ResolveClauseRangeFromReaderAsync(
            citationRef,
            queryScope,
            expected,
            hasStandardQualifier,
            cancellationToken);
        if (viaReader is not null) return viaReader;

        IReadOnlyList<SearchResult> hits;
        try
        {
            hits = await database.GetRangeCandidatesAsync(
                expected,
                queryScope,
                filter,
                cancellationToken);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        }

        var (matched, ambiguous) = await MatchStandardIdentityAsync(hits, citationRef, selectedStandards, identityCache, cancellationToken);
        if (matched.Count == 0)
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        var ordered = OrderByClauseNo(matched);
        var hitNumbers = ordered.Select(item => Normalize(item.ClauseNo)).ToHashSet(StringComparer.Ordinal);
        var allPresent = expected.All(number => hitNumbers.Contains(Normalize(number)));
        // 入口与候选都按条号自然顺序：第一条命中作为导航入口，全部成员作为 Candidates。
        var first = ordered[0];
        var candidates = ordered.Select(ToCandidate).ToList();
        if (allPresent && !ambiguous)
        {
            return new CitationResolution(
                citationRef,
                CitationState.Resolved,
                first.SourcePath,
                first.Anchor,
                candidates);
        }
        // 部分范围（至少一个有效候选但期望条目缺失）或标准身份歧义：不得伪装成完整命中。
        return new CitationResolution(
            citationRef,
            CitationState.Possible,
            null,
            null,
            candidates);
    }

    // ---- reader source 目录优先解析（SPEC 规则 3-6）----

    /// <summary>
    /// 在给定标准键范围内用 reader source 目录解析单条精确引用。
    /// 命中（目录内存在对应条目）返回按角色/自然页序选择后的结果；目录无命中返回 null。
    /// 不跨书猜测：限定身份时多个标准键命中按 SPEC 规则 7 保持 Possible。
    /// </summary>
    private async Task<CitationResolution?> ResolveExactFromReaderAsync(
        CitationRef citationRef,
        IReadOnlySet<string>? standardKeys,
        bool hasStandardQualifier,
        CancellationToken cancellationToken)
    {
        var addresses = await _readerIndex.Value.ResolveExactAddressAsync(
            standardKeys,
            citationRef.ClauseNo ?? string.Empty,
            cancellationToken);
        return BuildAddressResolution(citationRef, addresses, hasStandardQualifier, "exact", cancellationToken);
    }

    /// <summary>整节：reader source 目录命中返回按角色/自然页序选择后的节起始地址。</summary>
    private async Task<CitationResolution?> ResolveWholeSectionFromReaderAsync(
        CitationRef citationRef,
        IReadOnlySet<string>? standardKeys,
        bool hasStandardQualifier,
        CancellationToken cancellationToken)
    {
        var addresses = await _readerIndex.Value.ResolveSectionAddressesAsync(
            standardKeys,
            citationRef.ClauseNo ?? string.Empty,
            cancellationToken);
        // SPEC 规则 5：节引用只匹配严格节边界（索引层完成），选择第一条并标注 section-start。
        return BuildAddressResolution(citationRef, addresses, hasStandardQualifier, "section-start", cancellationToken);
    }

    /// <summary>条文范围：全部成员必须在同一标准内；链接目标是范围起点，候选保留全部地址。</summary>
    private async Task<CitationResolution?> ResolveClauseRangeFromReaderAsync(
        CitationRef citationRef,
        IReadOnlySet<string>? standardKeys,
        IReadOnlyList<string> expected,
        bool hasStandardQualifier,
        CancellationToken cancellationToken)
    {
        var addresses = await _readerIndex.Value.ResolveRangeAddressesAsync(
            standardKeys,
            expected,
            cancellationToken);
        if (addresses.Count == 0) return null;
        var hitNumbers = addresses.Select(address => Normalize(address.ClauseNo)).ToHashSet(StringComparer.Ordinal);
        var allPresent = expected.All(number => hitNumbers.Contains(Normalize(number)));
        var candidates = addresses.Select(ToCandidate).ToList();
        if (!hasStandardQualifier || !allPresent)
        {
            // 无标准限定或范围不完整：不得伪装成已定位。
            return new CitationResolution(citationRef, CitationState.Possible, null, null, candidates);
        }
        if (addresses.Select(address => address.StandardKey).Distinct(StringComparer.Ordinal).Count() > 1)
            return new CitationResolution(citationRef, CitationState.Possible, null, null, candidates);
        var best = addresses[0];
        return new CitationResolution(
            citationRef,
            CitationState.Resolved,
            best.SourcePath,
            best.Anchor,
            candidates,
            best with
            {
                State = CitationState.Resolved,
                Diagnostic = $"range:{best.Diagnostic}"
            });
    }

    /// <summary>
    /// 把 reader source 目录命中转换为三态结果：按 SPEC 规则 4/5 排序后第一个地址为目标，
    /// 全部地址保留为候选。无标准限定 → Possible；限定身份多键命中 → Possible；否则 Resolved。
    /// </summary>
    private static CitationResolution? BuildAddressResolution(
        CitationRef citationRef,
        IReadOnlyList<CitationAddress> addresses,
        bool hasStandardQualifier,
        string kind,
        CancellationToken cancellationToken)
    {
        if (addresses.Count == 0) return null;
        cancellationToken.ThrowIfCancellationRequested();
        var candidates = addresses.Select(ToCandidate).ToList();
        if (!hasStandardQualifier)
        {
            // SPEC 规则 7：无唯一验证的标准+来源+锚点不得渲染为已定位蓝链接。
            return new CitationResolution(citationRef, CitationState.Possible, null, null, candidates);
        }
        if (addresses.Select(address => address.StandardKey).Distinct(StringComparer.Ordinal).Count() > 1)
            return new CitationResolution(citationRef, CitationState.Possible, null, null, candidates);
        var best = addresses[0];
        return new CitationResolution(
            citationRef,
            CitationState.Resolved,
            best.SourcePath,
            best.Anchor,
            candidates,
            best with
            {
                State = CitationState.Resolved,
                Diagnostic = $"{kind}:{best.Diagnostic}"
            });
    }

    /// <summary>结构化库无法解析身份时：由 reader source 目录显示名/别名独立判定身份后解析单条。</summary>
    private async Task<CitationResolution> ResolveExactViaReaderIdentityAsync(
        CitationRef citationRef,
        IReadOnlySet<string> selectedStandards,
        IDictionary<string, IReadOnlySet<string>?> identityCache,
        CancellationToken cancellationToken)
    {
        var keys = await MatchReaderStandardKeysCachedAsync(citationRef, selectedStandards, identityCache, cancellationToken);
        if (keys is { Count: 0 })
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        return await ResolveExactFromReaderAsync(citationRef, keys, true, cancellationToken)
            ?? new CitationResolution(citationRef, CitationState.Pending, null, null, []);
    }

    /// <summary>结构化库无法解析身份时：reader source 目录独立判定身份后解析整节。</summary>
    private async Task<CitationResolution> ResolveWholeSectionViaReaderIdentityAsync(
        CitationRef citationRef,
        IReadOnlySet<string> selectedStandards,
        IDictionary<string, IReadOnlySet<string>?> identityCache,
        CancellationToken cancellationToken)
    {
        var keys = await MatchReaderStandardKeysCachedAsync(citationRef, selectedStandards, identityCache, cancellationToken);
        if (keys is { Count: 0 })
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        return await ResolveWholeSectionFromReaderAsync(citationRef, keys, true, cancellationToken)
            ?? new CitationResolution(citationRef, CitationState.Pending, null, null, []);
    }

    /// <summary>结构化库无法解析身份时：reader source 目录独立判定身份后解析条文范围。</summary>
    private async Task<CitationResolution> ResolveClauseRangeViaReaderIdentityAsync(
        CitationRef citationRef,
        IReadOnlySet<string> selectedStandards,
        IDictionary<string, IReadOnlySet<string>?> identityCache,
        CancellationToken cancellationToken)
    {
        var expected = TryExpandRange(citationRef.ClauseNo);
        if (expected is null)
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        var keys = await MatchReaderStandardKeysCachedAsync(citationRef, selectedStandards, identityCache, cancellationToken);
        if (keys is { Count: 0 })
            return new CitationResolution(citationRef, CitationState.Pending, null, null, []);
        return await ResolveClauseRangeFromReaderAsync(citationRef, keys, expected, true, cancellationToken)
            ?? new CitationResolution(citationRef, CitationState.Pending, null, null, []);
    }

    /// <summary>
    /// 按引用携带的标准限定过滤候选：限定时先经 Standards + StandardAliases 解析身份键
    /// （与勾选范围求交），命中结果之外的同号条文一律不返回；无限定时按标准身份分组，
    /// 多个不同标准身份视为歧义。
    /// 返回匹配候选，并通过 <paramref name="ambiguous"/> 报告标准身份是否无法唯一确定。
    /// </summary>
    private async Task<(IReadOnlyList<SearchResult> Matched, bool Ambiguous)> MatchStandardIdentityAsync(
        IEnumerable<SearchResult> hits,
        CitationRef citationRef,
        IReadOnlySet<string> selectedStandards,
        IDictionary<string, IReadOnlySet<string>?> identityCache,
        CancellationToken cancellationToken)
    {
        var list = hits.Where(item => item.ContentKind == "Clause").ToList();
        var hasStandardQualifier =
            !string.IsNullOrWhiteSpace(citationRef.StandardName) ||
            !string.IsNullOrWhiteSpace(citationRef.StandardCode);
        if (hasStandardQualifier)
        {
            var identityKeys = await ResolveIdentityKeysCachedAsync(citationRef, selectedStandards, identityCache, cancellationToken);
            // 限定身份无匹配（或不在勾选范围）：不暴露任何跨书候选。
            if (identityKeys is not { Count: > 0 })
                return ([], false);
            var matched = list
                .Where(item => identityKeys.Contains(StandardIdentity.KeyFromSourcePath(item.SourcePath), StringComparer.Ordinal))
                .ToList();
            // 限定词命中多个标准身份（如“规范”）仍属歧义，不得升级为已定位。
            var ambiguous = identityKeys.Count > 1 ||
                            matched.Select(item => item.StandardName).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;
            return (matched, ambiguous);
        }
        var byStandard = list
            .GroupBy(item => item.StandardName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.ToList())
            .ToList();
        var byStandardAmbiguous = byStandard.Count > 1;
        // 唯一标准身份：返回该组全部候选；歧义时保留全部候选供展示，但状态只能是 Possible。
        return byStandard.Count == 1 ? (byStandard[0], false) : (list, byStandardAmbiguous);
    }

    /// <summary>
    /// 通过 LibraryDatabase 把引用名称/编号解析为具体规范文件夹键（与勾选范围求交），
    /// 并按本次解析操作缓存结果。限定身份无匹配时返回空集合。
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

    /// <summary>
    /// 通过 reader source 目录索引解析引用身份（显示名直接匹配 + Standards/StandardAliases
    /// 别名兜底），与勾选范围求交，并按本次解析操作缓存结果。限定身份无匹配时返回空集合。
    /// </summary>
    private async Task<IReadOnlySet<string>?> MatchReaderStandardKeysCachedAsync(
        CitationRef citationRef,
        IReadOnlySet<string> selectedStandards,
        IDictionary<string, IReadOnlySet<string>?> cache,
        CancellationToken cancellationToken)
    {
        var cacheKey = $"reader\u0001{citationRef.StandardName ?? string.Empty}\u0001{citationRef.StandardCode ?? string.Empty}";
        if (cache.TryGetValue(cacheKey, out var cached)) return cached;
        var resolved = await _readerIndex.Value.MatchStandardKeysAsync(
            citationRef.StandardName,
            citationRef.StandardCode,
            selectedStandards,
            cancellationToken);
        cache[cacheKey] = resolved;
        return resolved;
    }

    private static IReadOnlyList<SearchResult> OrderByClauseNo(IReadOnlyList<SearchResult> hits) =>
        hits.OrderBy(item => item.ClauseNo, new ClauseNumberComparer()).ThenBy(item => item.Id).ToList();

    /// <summary>
    /// 展开条文范围：端点层数一致（≥2）、各段为纯数字、前 L-1 段相同（同节内连续）、
    /// 顺序合法且展开条数在安全上限内才返回期望编号列表；否则返回 null（Pending，不猜测）。
    /// </summary>
    private static IReadOnlyList<string>? TryExpandRange(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var normalized = raw.Trim().Replace("．", ".", StringComparison.Ordinal);
        var match = System.Text.RegularExpressions.Regex.Match(
            normalized,
            @"^(?<start>\d{1,3}(?:\.\d{1,3}){1,4})-(?<end>\d{1,3}(?:\.\d{1,3}){1,4})$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        if (!match.Success) return null;
        var startParts = match.Groups["start"].Value.Split('.');
        var endParts = match.Groups["end"].Value.Split('.');
        if (startParts.Length != endParts.Length || startParts.Length < 2) return null;
        for (var index = 0; index < startParts.Length - 1; index++)
        {
            // 前 L-1 段必须逐字相同，只允许同节内最后一层连续递增，避免跨节/跨章猜测。
            if (!string.Equals(startParts[index], endParts[index], StringComparison.Ordinal)) return null;
        }
        var startLast = int.Parse(startParts[^1], System.Globalization.CultureInfo.InvariantCulture);
        var endLast = int.Parse(endParts[^1], System.Globalization.CultureInfo.InvariantCulture);
        if (startLast > endLast) return null; // 倒序
        var count = endLast - startLast + 1;
        if (count > MaxRangeExpandCount) return null; // 过大无法安全展开
        var prefix = string.Join(".", startParts[..^1]);
        var expanded = new List<string>(count);
        for (var number = startLast; number <= endLast; number++)
            expanded.Add($"{prefix}.{number}");
        return expanded;
    }

    private const int MaxRangeExpandCount = 60;

    private static bool IsValidNumberedLocation(string value) =>
        !string.IsNullOrWhiteSpace(value) &&
        System.Text.RegularExpressions.Regex.IsMatch(
            value,
            @"^\d{1,3}(?:\.\d{1,3}){1,4}$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>按条号段数字自然排序（3.4.10 排在 3.4.2 之后），不支持段数字解析时回退字典序。</summary>
    private sealed class ClauseNumberComparer : IComparer<string>
    {
        public int Compare(string? left, string? right)
        {
            var leftParts = (left ?? string.Empty).Replace("．", ".", StringComparison.Ordinal).Split('.');
            var rightParts = (right ?? string.Empty).Replace("．", ".", StringComparison.Ordinal).Split('.');
            for (var index = 0; index < Math.Min(leftParts.Length, rightParts.Length); index++)
            {
                var leftParsed = int.TryParse(leftParts[index], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var leftNumber);
                var rightParsed = int.TryParse(rightParts[index], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var rightNumber);
                if (leftParsed && rightParsed)
                {
                    if (leftNumber != rightNumber) return leftNumber.CompareTo(rightNumber);
                }
                else
                {
                    var ordinal = string.Compare(leftParts[index], rightParts[index], StringComparison.Ordinal);
                    if (ordinal != 0) return ordinal;
                }
            }
            return leftParts.Length.CompareTo(rightParts.Length);
        }
    }

    private static CitationCandidate ToCandidate(SearchResult result) =>
        new(result.StandardName, result.ClauseNo, result.SourcePath, result.Anchor, result.Score, result.ContentKind);

    private static CitationCandidate ToCandidate(CitationAddress address) =>
        new(address.StandardName, address.ClauseNo, address.SourcePath, address.Anchor, 100000.0, "Clause");

    /// <summary>引用是否明确请求条文说明：仅第四字段（款号/子项）或位置字段明确出现
    /// “条文说明/附条文说明/为什么规定”字样时才算请求；标准身份里的 “[附条文说明]”
    /// 装饰只表示身份归属，默认来源角色仍保持 Normative，不因装饰而切换。</summary>
    private static bool ExplicitlyRequestsExplanation(CitationRef citationRef)
    {
        var sub = citationRef.SubItem ?? string.Empty;
        if (sub.Contains("条文说明", StringComparison.Ordinal) ||
            sub.Contains("附条文说明", StringComparison.Ordinal) ||
            sub.Contains("为什么规定", StringComparison.Ordinal))
            return true;
        var clause = citationRef.ClauseNo ?? string.Empty;
        return clause.Contains("条文说明", StringComparison.Ordinal) ||
               clause.Contains("附条文说明", StringComparison.Ordinal) ||
               clause.Contains("为什么规定", StringComparison.Ordinal);
    }

    private static string Normalize(string value) => string.Concat(value
        .Replace("．", ".", StringComparison.Ordinal)
        .Where(character => !char.IsWhiteSpace(character)))
        .TrimEnd('款');
}

internal static class StandardIdentityMatcher
{
    private static readonly Regex StandardCode = new(
        @"(?:GB(?:/T)?|GBJ|JGJ(?:/T)?|CECS|DL(?:/T)?|DBJ|JC(?:/T)?|JG(?:/T)?|CJ(?:/T)?|T)\s*\d{1,6}(?:[-－]\d{4})?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Edition = new(
        @"[（(]\s*\d{4}\s*年版\s*[)）]",
        RegexOptions.Compiled);

    internal static bool Matches(string? referenceName, string? referenceCode, string candidateName)
    {
        var candidate = NormalizeName(candidateName);
        var name = NormalizeName(referenceName);
        // 规范化后的 candidate 为空（如纯编号 alias GB50010）时不得参与包含匹配：
        // "" 是任意字符串的子串，会让仅含编号 alias 的标准错误匹配任意中文引用名。
        // 纯编号引用名（如 GB50011）仍走下方 code 分支经 ContainsCode 匹配对应 alias。
        if (name.Length >= 4 && candidate.Length > 0 &&
            (candidate.Contains(name, StringComparison.OrdinalIgnoreCase) ||
             name.Contains(candidate, StringComparison.OrdinalIgnoreCase)))
            return true;

        var expectedCode = NormalizeCode(referenceCode);
        if (expectedCode.Length == 0)
            expectedCode = NormalizeCode(StandardCode.Match(referenceName ?? string.Empty).Value);
        return expectedCode.Length > 0 && ContainsCode(candidateName, expectedCode);
    }

    /// <summary>候选文本中是否包含规范化编号（带边界，避免 GB5001 误配 GB50010；
    /// 引用编号是候选编号的前缀时也匹配，如 GB50011 → GB50011-2010）。</summary>
    internal static bool ContainsCode(string candidateText, string expectedCode)
    {
        var candidate = NormalizeCode(candidateText);
        var expected = NormalizeCode(expectedCode);
        if (expected.Length == 0 || candidate.Length == 0) return false;
        var index = candidate.IndexOf(expected, StringComparison.Ordinal);
        while (index >= 0)
        {
            var beforeOk = index == 0 || !char.IsLetterOrDigit(candidate[index - 1]);
            var afterIndex = index + expected.Length;
            var afterOk = afterIndex >= candidate.Length || !char.IsLetterOrDigit(candidate[afterIndex]);
            if (beforeOk && afterOk) return true;
            index = candidate.IndexOf(expected, index + 1, StringComparison.Ordinal);
        }
        return false;
    }

    private static string NormalizeName(string? value)
    {
        var text = Edition.Replace(value ?? string.Empty, string.Empty);
        text = StandardCode.Replace(text, string.Empty)
            .Replace("附条文说明", string.Empty, StringComparison.Ordinal)
            .Replace("条文说明", string.Empty, StringComparison.Ordinal);
        return string.Concat(text.Where(character => !char.IsWhiteSpace(character) &&
            character is not '《' and not '》' and not '[' and not ']' and not '【' and not '】'));
    }

    private static string NormalizeCode(string? value) =>
        string.Concat((value ?? string.Empty).Where(character => !char.IsWhiteSpace(character)))
            .Replace('－', '-').Replace('—', '-').ToUpperInvariant();
}
