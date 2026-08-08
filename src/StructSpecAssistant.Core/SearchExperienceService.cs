using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

/// <summary>Local, deterministic query understanding and second-pass ranking.
/// It never fabricates evidence and works when the AI provider is unavailable.</summary>
public static class SearchExperienceService
{
    private static readonly (string Topic, string[] Terms)[] Topics =
    [
        ("荷载与组合", ["荷载", "标准值", "组合", "频遇", "永久"]),
        ("配筋与构造", ["配筋", "钢筋", "箍筋", "纵筋", "构造", "保护层", "间距"]),
        ("连接与节点", ["锚固", "搭接", "节点", "连接"]),
        ("抗震", ["抗震", "设防", "地震", "延性"]),
        ("承载力与变形", ["承载力", "验算", "挠度", "裂缝", "稳定"]),
        ("公式与参数", ["公式", "系数", "变量", "\\", "ξ", "φ"])
    ];

    public static QueryUnderstanding Understand(string question, string? previousQuestion = null)
    {
        var trimmed = question.Trim();
        var inherit = !string.IsNullOrWhiteSpace(previousQuestion) &&
                      Regex.IsMatch(trimmed, "^(那|那么|这个|其|上述|前面|同样|分别)");
        var effective = inherit ? $"{previousQuestion}。追问：{trimmed}" : trimmed;
        var intent = Regex.IsMatch(effective, @"(?<!\d)\d{1,2}(?:\.\d{1,3}){1,4}(?!\d)")
            ? QueryIntent.ExactClause
            : ContainsAny(effective, "多少", "取值", "标准值", "系数", "kN", "MPa") ? QueryIntent.NumericValue
            : ContainsAny(effective, "公式", "变量", "计算式") ? QueryIntent.Formula
            : ContainsAny(effective, "对比", "区别", "不同", "分别") ? QueryIntent.Comparison
            : ContainsAny(effective, "清单", "核查", "检查", "是否满足") ? QueryIntent.Checklist
            : ContainsAny(effective, "全部", "有哪些", "构造要求", "设计要求", "怎么设计", "如何设计", "汇总") ? QueryIntent.ConstructionSummary
            : QueryIntent.General;
        var required = new List<string>();
        if (ContainsAny(effective, "抗震", "地震")) required.Add("抗震等级/设防烈度");
        if (ContainsAny(effective, "梁", "柱", "板", "墙")) required.Add("构件类型与截面/材料等级");
        if (ContainsAny(effective, "荷载", "使用荷载")) required.Add("房间或使用类别");
        var isBareEngineeringObject = Regex.IsMatch(
            trimmed,
            @"^\s*(梁|柱|板|墙|基础|地基|桩|节点|连接|抗震|荷载)(?:怎么设计|如何设计|设计)?[？?。！!]*\s*$");
        return new(
            intent,
            effective,
            required,
            intent is QueryIntent.ConstructionSummary or QueryIntent.Checklist || isBareEngineeringObject,
            inherit);
    }

    public static SearchExperience Organize(
        QueryUnderstanding understanding,
        IReadOnlyList<SearchResult> candidates,
        IReadOnlyList<SearchResult> linkedEvidence)
    {
        var reranked = candidates.Select((result, index) => result with
        {
            Score = result.Score + RerankBonus(understanding, result, index),
            MatchReason = $"{result.MatchReason} + 本地重排"
        }).OrderByDescending(item => item.Score).ToList();

        var balanced = Balance(understanding, reranked, reranked.Count);
        var groups = new Dictionary<string, IReadOnlyList<SearchResult>>(StringComparer.Ordinal);
        foreach (var topic in Topics)
        {
            var matched = balanced.Where(item => topic.Terms.Any(term =>
                item.Body.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                item.ClauseNo.Contains(term, StringComparison.OrdinalIgnoreCase))).Take(12).ToList();
            if (matched.Count > 0) groups[topic.Topic] = matched;
        }
        if (groups.Count == 0 && balanced.Count > 0) groups["相关条文"] = balanced.Take(12).ToList();

        var expanded = balanced.Concat(linkedEvidence.Where(linked =>
            !balanced.Any(result => result.ContentKind == linked.ContentKind && result.Id == linked.Id)))
            .ToList();
        var coverage = BuildCoverage(understanding, expanded, groups);
        var conflicts = DetectConflicts(understanding, expanded);
        return new(understanding, expanded, groups, linkedEvidence, coverage, conflicts);
    }

    /// <summary>
    /// Keeps the first screen clause-first while still surfacing tables and formulas.
    /// Clause results are round-robin diversified by standard for broad questions.
    /// </summary>
    public static IReadOnlyList<SearchResult> Balance(
        QueryUnderstanding understanding,
        IReadOnlyList<SearchResult> ranked,
        int limit)
    {
        if (limit <= 0 || ranked.Count == 0) return [];

        var clauses = DiversifyClauses(ranked.Where(item => item.ContentKind == "Clause"));
        var tables = ranked.Where(item => item.ContentKind == "Table").OrderByDescending(item => item.Score).ToList();
        var figures = ranked.Where(item => item.ContentKind is "Figure" or "Formula").OrderByDescending(item => item.Score).ToList();
        var pages = ranked.Where(item => item.ContentKind is not ("Clause" or "Table" or "Figure" or "Formula"))
            .OrderByDescending(item => item.Score).ToList();

        var pattern = understanding.Intent switch
        {
            QueryIntent.ExactClause => new[] { "C", "C", "C", "C", "C", "T", "F" },
            QueryIntent.NumericValue => new[] { "C", "C", "T", "C", "T", "F" },
            QueryIntent.Formula => new[] { "C", "F", "C", "F", "T" },
            QueryIntent.ConstructionSummary or QueryIntent.Checklist =>
                new[] { "C", "C", "C", "C", "C", "T", "F" },
            _ => new[] { "C", "C", "C", "C", "T", "F", "P" }
        };

        var result = new List<SearchResult>(Math.Min(limit, ranked.Count));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["C"] = 0, ["T"] = 0, ["F"] = 0, ["P"] = 0
        };
        IReadOnlyList<SearchResult> Bucket(string kind) => kind switch
        {
            "C" => clauses,
            "T" => tables,
            "F" => figures,
            _ => pages
        };

        while (result.Count < limit)
        {
            var added = false;
            foreach (var kind in pattern)
            {
                var bucket = Bucket(kind);
                var index = indexes[kind];
                while (index < bucket.Count)
                {
                    var item = bucket[index++];
                    indexes[kind] = index;
                    if (!seen.Add($"{item.ContentKind}:{item.Id}")) continue;
                    result.Add(item);
                    added = true;
                    break;
                }
                if (result.Count >= limit) break;
            }
            if (!added) break;
        }

        if (result.Count < limit)
        {
            foreach (var item in ranked.OrderByDescending(item => item.Score))
            {
                if (!seen.Add($"{item.ContentKind}:{item.Id}")) continue;
                result.Add(item);
                if (result.Count >= limit) break;
            }
        }
        return result;
    }

    private static List<SearchResult> DiversifyClauses(IEnumerable<SearchResult> clauses)
    {
        var groups = clauses.OrderByDescending(item => item.Score)
            .GroupBy(item => item.StandardName, StringComparer.Ordinal)
            .Select(group => new Queue<SearchResult>(group))
            .ToList();
        var result = new List<SearchResult>();
        while (groups.Count > 0)
        {
            foreach (var group in groups)
                result.Add(group.Dequeue());
            groups.RemoveAll(group => group.Count == 0);
        }
        return result;
    }

    public static IReadOnlyList<string> ExtractClauseReferences(string text) =>
        Regex.Matches(text, @"(?<!\d)\d{1,2}(?:\.\d{1,3}){1,4}(?!\d)")
            .Select(match => match.Value).Distinct(StringComparer.Ordinal).Take(12).ToList();

    public static IReadOnlyList<string> ExtractLatexVariables(string latex) =>
        Regex.Matches(latex, @"(?<![A-Za-z])(?:\\?[A-Za-zα-ωΑ-Ωξφγβδ]+)(?![A-Za-z])")
            .Select(match => match.Value).Where(value => value.Length <= 16)
            .Distinct(StringComparer.Ordinal).Take(24).ToList();

    private static double RerankBonus(QueryUnderstanding understanding, SearchResult result, int rank)
    {
        var bonus = Math.Max(0, 80 - rank);
        var searchable = $"{result.StandardName} {result.ClauseNo} {result.Body}";
        if (searchable.Contains(understanding.EffectiveQuestion, StringComparison.OrdinalIgnoreCase))
            bonus += 2_000;
        var matchedTerms = SearchTermExtractor.Extract(understanding.EffectiveQuestion)
            .Where(term => term.Length is >= 2 and <= 8)
            .Take(16)
            .Count(term => searchable.Contains(term, StringComparison.OrdinalIgnoreCase));
        bonus += matchedTerms * 90;
        foreach (var component in new[] { "梁", "柱", "板", "墙", "桩", "基础", "节点" })
        {
            if (!understanding.EffectiveQuestion.Contains(component, StringComparison.Ordinal)) continue;
            bonus += searchable.Contains(component, StringComparison.Ordinal) ? 1_500 : -800;
        }
        if (understanding.Intent == QueryIntent.ExactClause && result.MatchReason.Contains("精确", StringComparison.Ordinal)) bonus += 10_000;
        if (understanding.Intent == QueryIntent.NumericValue && result.ContentKind == "Table") bonus += 240;
        if (understanding.Intent == QueryIntent.Formula && result.ContentKind is "Formula" or "Figure") bonus += 240;
        if (understanding.Intent == QueryIntent.ConstructionSummary && result.ContentKind == "Clause") bonus += 100;
        if (understanding.RequiredConditions.Count > 0 && result.Body.Contains("应", StringComparison.Ordinal)) bonus += 25;
        return bonus;
    }

    private static IReadOnlyList<string> BuildCoverage(QueryUnderstanding understanding,
        IReadOnlyList<SearchResult> results,
        IReadOnlyDictionary<string, IReadOnlyList<SearchResult>> groups)
    {
        var notes = new List<string>
        {
            $"本地召回 {results.Count} 条；覆盖 {groups.Count} 个主题。"
        };
        if (understanding.RequiredConditions.Count > 0)
            notes.Add($"回答前仍建议确认：{string.Join("、", understanding.RequiredConditions)}。" );
        if (understanding.IsBroad && groups.Count < 2)
            notes.Add("这是综合问题，但命中主题较少；建议补充构件、材料或抗震条件后再查。" );
        return notes;
    }

    private static IReadOnlyList<string> DetectConflicts(QueryUnderstanding understanding, IReadOnlyList<SearchResult> results)
    {
        var notes = new List<string>();
        if (results.Select(item => item.StandardName).Distinct(StringComparer.Ordinal).Count() > 1)
            notes.Add("结果来自多本规范；应以工程适用的现行主规范和条文适用条件为准。" );
        if (understanding.Intent == QueryIntent.NumericValue && results.Any(item => item.ContentKind == "Table") && results.Any(item => item.ContentKind == "Clause"))
            notes.Add("数值类结果同时命中条文和表格，请核对表题、单位及适用类别。" );
        return notes;
    }

    private static bool ContainsAny(string text, params string[] terms) => terms.Any(text.Contains);
}
