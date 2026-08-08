namespace StructSpecAssistant.Core;

/// <summary>Deterministic release gate for retrieved evidence before an answer request.</summary>
public sealed record EvidenceSufficiency(
    bool IsSufficient,
    IReadOnlyList<string> MissingDirections,
    int RecommendedSupplementCount);

public static class EvidenceSufficiencyGate
{
    public static EvidenceSufficiency Evaluate(QueryUnderstanding understanding, IReadOnlyList<SearchResult> evidence)
    {
        var missing = new List<string>();
        var usable = evidence.Where(item => item.CanUseAsAiEvidence).ToList();
        if (!usable.Any(item => item.ContentKind == "Clause")) missing.Add("直接条文");

        var decisionQuestion = ContainsAny(understanding.EffectiveQuestion,
            "\u600e\u4e48\u5b9a", "\u5982\u4f55\u5b9a", "\u5224\u5b9a", "\u6761\u4ef6", "\u662f\u5426", "\u9002\u7528");
        if (decisionQuestion && !usable.Any(item => item.ContentKind == "Table"))
            missing.Add("\u5224\u5b9a\u8868\u683c\u3001\u8868\u5934\u4e0e\u8868\u6ce8");

        if (understanding.Intent == QueryIntent.NumericValue && !usable.Any(item => item.ContentKind == "Table"))
            missing.Add("数值表格、单位与表注");
        if (understanding.Intent == QueryIntent.Formula && !usable.Any(item => item.ContentKind is "Formula" or "Figure"))
            missing.Add("公式、变量定义与适用条件");
        if (understanding.IsBroad && usable.Select(item => item.StandardName).Distinct(StringComparer.Ordinal).Count() < 2)
            missing.Add("关联规范或专项条文");
        if (understanding.RequiredConditions.Count > 0 && !usable.Any(item => ContainsAny(item.Body, "条件", "适用", "类别", "环境", "组合")))
            missing.Add("适用条件");

        return new(missing.Count == 0, missing, Math.Min(3, missing.Count));
    }

    private static bool ContainsAny(string value, params string[] terms) =>
        terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));
}
