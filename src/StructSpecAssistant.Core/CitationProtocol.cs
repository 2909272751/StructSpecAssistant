using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

/// <summary>AI 引用三态：已定位 / 可能对应 / 待核实。不得因模型提到条号就伪造已定位链接。</summary>
public enum CitationState
{
    /// <summary>精确匹配本地库的标准 + 条号，产出可点击的 SourcePath + Anchor。</summary>
    Resolved,
    /// <summary>标准或条号存在候选，但不足以精确锁定为唯一证据。</summary>
    Possible,
    /// <summary>本地库中未找到对应候选，或引用本身不完整/越范围，需人工核实。</summary>
    Pending
}

/// <summary>引用粒度：区分“整节/条文范围”与旧协议的单条（条/款/表/式）。</summary>
public enum CitationGranularity
{
    /// <summary>旧协议：精确单条（默认），第四字段为款号/表号/式号。</summary>
    ExactClause,
    /// <summary>整节引用：第三字段是节前缀（如 3.4），第四字段为“整节”。</summary>
    WholeSection,
    /// <summary>同层级连续条文范围：第三字段为 3.4.2-3.4.6，第四字段为“条文范围”。</summary>
    ClauseRange
}

/// <summary>解析出的单个规范引用（协议模型），不依赖 WPF。</summary>
public sealed record CitationRef(
    string Raw,
    string? StandardName,
    string? StandardCode,
    string? ClauseNo,
    string? SubItem,
    CitationGranularity Granularity = CitationGranularity.ExactClause);

/// <summary>本地查找命中的候选，保留精确 SourcePath + Anchor。</summary>
public sealed record CitationCandidate(
    string StandardName,
    string ClauseNo,
    string SourcePath,
    string Anchor,
    double Score,
    string ContentKind = "Clause");

/// <summary>一条引用的解析结果：三态 + 精确定位或候选。</summary>
public sealed record CitationResolution(
    CitationRef Ref,
    CitationState State,
    string? SourcePath,
    string? Anchor,
    IReadOnlyList<CitationCandidate> Candidates,
    CitationAddress? Address = null)
{
    public string StateLabel => State switch
    {
        CitationState.Resolved when Ref.Granularity == CitationGranularity.WholeSection => "整节已定位",
        CitationState.Resolved when Ref.Granularity == CitationGranularity.ClauseRange => "范围已定位",
        CitationState.Resolved => "已定位",
        CitationState.Possible when Ref.Granularity == CitationGranularity.WholeSection => "整节未完整定位",
        CitationState.Possible when Ref.Granularity == CitationGranularity.ClauseRange => "范围未完整定位",
        CitationState.Possible => "可能对应，请核对",
        _ => "待核实"
    };
}

/// <summary>整段文本的引用解析结果集合。</summary>
public sealed record CitationParseResult(
    IReadOnlyList<CitationRef> Refs,
    IReadOnlyList<CitationResolution> Resolutions);

/// <summary>
/// 容错解析普通中文规范引用，并优先解析稳定标记
/// [[NORM_REF|标准名称或编号|条号|款号/表号/式号]]。
/// 纯解析：不访问数据库，也不判定三态；三态由 resolver 完成。
/// </summary>
public static class CitationProtocolParser
{
    // 稳定标记：NORM_REF|标准名称或编号|条号|款号/表号/式号(可选)
    // 标准名可含“[附条文说明]”装饰（含半角方括号），字段分隔符只有竖线；
    // 位置字段随后由 IsStrictLocationToken 严格校验，畸形组合位置不会被静默接纳。
    private static readonly Regex StableMarkup = new(
        @"\[\[NORM_REF\|([^|]+?)\|([^|]+?)(?:\|([^|]+?))?\]\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 书名号标准名
    private static readonly Regex BookName = new(
        @"《([^》]{2,60})》",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 国家标准/行业标准编号：GB 50011-2010、GB50011—2010、JGJ 3-2010、JGJ3 等
    private static readonly Regex StandardCode = new(
        @"\b(?:GB|GB/T|JGJ|JGJ/T|CECS|DL/T|DBJ|T)\s*\d{1,6}(?:[-－]\d{4})?\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // 条文：第 6.3.3 条
    private static readonly Regex ClauseNo = new(
        @"第\s*((?:\d{1,2}\.)?\d{1,2}(?:\.\d{1,3}){1,3})\s*条",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 表：表 5.1.1 / 表5.1.1
    private static readonly Regex TableNo = new(
        @"表\s*((?:\d{1,2}\.)?\d{1,2}(?:\.\d{1,3}){1,3})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 式：式（6.3.3-1）/ 式(6.3.3) / 公式 6.3.3
    private static readonly Regex FormulaNo = new(
        @"(?:公式|式|式号)\s*[（(]?\s*((?:\d{1,2}\.)?\d{1,2}(?:\.\d{1,3}){1,3}(?:-\d+)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 款号：第 2 款
    private static readonly Regex SubItem = new(
        @"第\s*([一二三四五六七八九十\d]+)\s*款",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 容错变体：宽松匹配任意 [[...]] 块，仅当同时识别出规范身份与位置时才接纳。
    private static readonly Regex BracketVariant = new(
        @"\[\[([^\[\]]+?)\]\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 变体字段中的位置（条/表/式）识别：整字段必须是 6.4.5 / 表 5.1.1 / 式(6.3.3-1) 等。
    private static readonly Regex LocationField = new(
        @"^(?:第|表|式|公式|式号)?\s*[（(]?\s*(\d+(?:\.\d+){1,3}(?:-\d+)?)\s*[）)]?\s*(?:条|表|式|款)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 变体字段中的规范名称：书名号，或含“规范/标准/规程/手册”等特征词的中文。
    private static readonly Regex StandardNameField = new(
        @"^《([^》]{2,60})》$|[\u4e00-\u9fff]{2,60}(?:规范|标准|规程|手册|图集)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 变体字段中的款号（子项）：单个数字 2 / 第 2 款。
    private static readonly Regex SubItemField = new(
        @"^(?:第\s*)?([一二三四五六七八九十\d]{1,4})\s*款?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 严格位置 token（NORM_REF 第三字段）：精确条号可带歧义后缀（6.2.13-2）、
    // 整节前缀（3.4）、连续条文范围（3.4.2-3.4.6）。
    // 含中文标点、列表或多个位置的畸形组合位置不得静默变成普通精确条文。
    private static readonly Regex ExactLocationToken = new(
        @"^\d{1,3}(?:[．.]\d{1,3}){1,4}(?:-\d{1,3})?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SectionLocationToken = new(
        @"^\d{1,3}(?:[．.]\d{1,3}){1,4}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RangeLocationToken = new(
        @"^\d{1,3}(?:[．.]\d{1,3}){1,4}-\d{1,3}(?:[．.]\d{1,3}){1,4}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// 从一段 AI 文本中提取引用。优先稳定标记；其余用容错 regex 识别普通中文引用。
    /// 返回时尚未判定三态（全部待解析）。
    /// </summary>
    public static IReadOnlyList<CitationRef> Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var refs = new List<CitationRef>();
        foreach (Match match in StableMarkup.Matches(text))
        {
            var standard = Unwrap(match.Groups[1].Value);
            var clause = NormalizeClause(match.Groups[2].Value);
            var sub = match.Groups[3].Success ? Unwrap(match.Groups[3].Value) : null;
            // 第四字段“整节 / 条文范围”是引用粒度而不是款号；旧“第2款”等仍为 SubItem。
            var granularity = CitationGranularity.ExactClause;
            if (!string.IsNullOrWhiteSpace(sub))
            {
                if (string.Equals(sub.Trim(), "整节", StringComparison.Ordinal))
                {
                    granularity = CitationGranularity.WholeSection;
                    sub = null;
                }
                else if (sub.Contains("条文范围", StringComparison.Ordinal))
                {
                    granularity = CitationGranularity.ClauseRange;
                    sub = null;
                }
                else
                {
                    var subItemMatch = SubItemField.Match(sub.Trim());
                    if (subItemMatch.Success) sub = subItemMatch.Groups[1].Value;
                }
            }
            if (granularity == CitationGranularity.ClauseRange)
                clause = NormalizeRangeConnector(clause);
            // 严格位置 token 校验：畸形组合位置（含中文标点、列表、多个位置）保留原文并
            // 退化为精确条文（数据库查询必不命中 → 待核实），绝不静默当作正常条号解析。
            if (!IsStrictLocationToken(clause, granularity))
            {
                clause = match.Groups[2].Value.Trim();
                granularity = CitationGranularity.ExactClause;
            }
            refs.Add(new CitationRef(match.Value, standard, string.IsNullOrWhiteSpace(standard) ? null : TryExtractCode(standard), clause, sub, granularity));
        }

        // 容错变体：宽松 [[...]] 块，需同时识别规范身份（名称/编号）与位置（条/表/式）。
        // 正式 NORM_REF 已在上方解析，这里跳过以免重复；无身份或位置的块不接纳。
        foreach (Match match in BracketVariant.Matches(text))
        {
            var inner = match.Groups[1].Value.Trim();
            if (inner.StartsWith("NORM_REF", StringComparison.OrdinalIgnoreCase)) continue;
            var variant = ParseBracketVariant(match.Value, inner);
            if (variant is not null) refs.Add(variant);
        }

        // 普通引用：先按条/表/式识别位置，再向前取最近的标准名。
        var candidates = new List<(int Index, CitationRef Ref)>();
        var clauseMatches = ClauseNo.Matches(text);
        foreach (Match match in clauseMatches)
            candidates.Add((match.Index, new CitationRef(match.Value, null, null, NormalizeClause(match.Groups[1].Value), MatchSub(text, match.Index))));
        foreach (Match match in TableNo.Matches(text))
            if (!candidates.Any(c => IsOverlap(c.Index, match.Index)))
                candidates.Add((match.Index, new CitationRef(match.Value, null, null, NormalizeClause(match.Groups[1].Value), null)));
        foreach (Match match in FormulaNo.Matches(text))
            if (!candidates.Any(c => IsOverlap(c.Index, match.Index)))
                candidates.Add((match.Index, new CitationRef(match.Value, null, null, NormalizeClause(match.Groups[1].Value), null)));

        foreach (var (index, citationRef) in candidates.OrderBy(item => item.Index).DistinctBy(item => $"{item.Index}|{item.Ref.ClauseNo}|{item.Ref.SubItem}"))
        {
            var standard = ResolveNearestStandard(text, index);
            refs.Add(citationRef with { StandardName = standard.Name, StandardCode = standard.Code });
        }
        return refs;
    }

    /// <summary>按去重后的引用集合。</summary>
    public static IReadOnlyList<CitationRef> ParseDistinct(string text) =>
        Parse(text).DistinctBy(item => $"{item.StandardName}|{item.StandardCode}|{item.ClauseNo}|{item.SubItem}|{item.Granularity}").ToList();

    /// <summary>
    /// 解析容错变体 [[...]]：字段顺序可互换（名称/编号在前），但必须同时含规范身份
    /// （可识别的名称或编号）与位置（条/表/式号），否则不接纳，避免把任意 [[a|b]] 误判。
    /// </summary>
    private static CitationRef? ParseBracketVariant(string raw, string inner)
    {
        var parts = inner.Split('|')
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();
        if (parts.Count < 2) return null;

        string? name = null;
        string? code = null;
        var locations = new List<string>();
        var subItems = new List<string>();

        foreach (var part in parts)
        {
            var locationMatch = LocationField.Match(part);
            if (locationMatch.Success)
            {
                locations.Add(NormalizeClause(locationMatch.Groups[1].Value));
                continue;
            }
            var codeMatch = StandardCode.Match(part);
            if (code is null && codeMatch.Success)
            {
                code = codeMatch.Value.Trim().Replace(" ", string.Empty);
                continue;
            }
            if (name is null && IsStandardNameField(part))
            {
                name = ExtractBookName(part) ?? part;
                continue;
            }
            var subMatch = SubItemField.Match(part);
            if (subMatch.Success && !subItems.Contains(subMatch.Groups[1].Value, StringComparer.Ordinal))
            {
                subItems.Add(subMatch.Groups[1].Value);
                continue;
            }
        }

        // 规范身份 + 位置缺一不可；多个位置（组合引用）不接纳，避免静默拆成 条号+款号。
        if (name is null && code is null) return null;
        if (locations.Count != 1) return null;

        var clause = locations[0];
        var sub = subItems.FirstOrDefault();
        return new CitationRef(raw, name, code, clause, sub);
    }

    private static bool IsStandardNameField(string value) =>
        StandardNameField.IsMatch(value) && !LocationField.IsMatch(value) && !StandardCode.IsMatch(value);

    private static string? ExtractBookName(string value)
    {
        var match = BookName.Match(value);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static bool IsOverlap(int aIndex, int bIndex) => Math.Abs(aIndex - bIndex) <= 12;

    private static (string? Name, string? Code) ResolveNearestStandard(string text, int atIndex)
    {
        string? name = null;
        string? code = null;
        var window = text[..Math.Min(atIndex, text.Length)];
        var book = BookName.Matches(window);
        if (book.Count > 0) name = book[^1].Groups[1].Value.Trim();
        var codeMatch = StandardCode.Matches(window);
        if (codeMatch.Count > 0) code = codeMatch[^1].Value.Trim().Replace(" ", string.Empty);
        if (name is null && code is null)
        {
            // 引用与书名号/编号之间无标准名，视为通用引用（不限标准）。
        }
        return (name, code);
    }

    private static string? MatchSub(string text, int clauseIndex)
    {
        var tail = text[clauseIndex..];
        var match = SubItem.Match(tail);
        return match.Success ? match.Groups[1].Value.Trim() : null;
    }

    private static string NormalizeClause(string value) =>
        value.Trim().TrimEnd('。', '；', '、', '，', ' ', '款').Replace("．", ".", StringComparison.Ordinal);

    /// <summary>把中文连接号/波浪号等归一化为半角短横线，供条文范围解析使用。</summary>
    private static string NormalizeRangeConnector(string value) => value
        .Replace("～", "-", StringComparison.Ordinal)
        .Replace("~", "-", StringComparison.Ordinal)
        .Replace("－", "-", StringComparison.Ordinal)
        .Replace("—", "-", StringComparison.Ordinal);

    /// <summary>位置 token 必须符合对应粒度的严格数字点分格式；否则视为畸形引用（保持待核实）。</summary>
    private static bool IsStrictLocationToken(string clause, CitationGranularity granularity) => granularity switch
    {
        CitationGranularity.WholeSection => SectionLocationToken.IsMatch(clause),
        CitationGranularity.ClauseRange => RangeLocationToken.IsMatch(clause),
        _ => ExactLocationToken.IsMatch(clause)
    };

    private static string? TryExtractCode(string standard)
    {
        var match = StandardCode.Match(standard);
        return match.Success ? match.Value.Trim().Replace(" ", string.Empty) : null;
    }

    private static string? Unwrap(string value) => value.Trim();
}
