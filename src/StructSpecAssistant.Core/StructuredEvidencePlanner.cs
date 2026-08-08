namespace StructSpecAssistant.Core;

/// <summary>
/// Converts an engineering question into explicit, local-only evidence tasks.
/// It is deterministic: the remote model never chooses sources or fabricates a plan.
/// </summary>
public static class StructuredEvidencePlanner
{
    public static IReadOnlyList<EvidenceRetrievalTask> Build(QueryUnderstanding understanding)
    {
        var question = understanding.EffectiveQuestion;
        var tasks = new List<EvidenceRetrievalTask>
        {
            new("direct", "直接条文", "查找直接回答问题的规范条文", question)
        };
        AddUniversalCoverage(tasks, question);
        switch (understanding.Intent)
        {
            case QueryIntent.NumericValue:
                tasks.Add(new("numeric-table", "数值与表格", "核对标准值、单位、表头和类别", $"{question} 标准值 系数 表"));
                tasks.Add(new("numeric-condition", "适用条件", "核对取值的房间、类别及组合条件", $"{question} 条件 适用"));
                break;
            case QueryIntent.Formula:
                tasks.Add(new("formula", "公式与变量", "查找计算式、符号定义和适用范围", $"{question} 公式 参数"));
                tasks.Add(new("formula-condition", "前提条件", "核对公式对应的构件和工况", $"{question} 条件"));
                break;
            case QueryIntent.ConstructionSummary:
            case QueryIntent.Checklist:
                tasks.Add(new("general-rule", "通用要求", "查找通用规范或总则中的约束", $"{question} 通用 要求"));
                tasks.Add(new("detail-rule", "专项构造", "查找构件、材料、连接或抗震专项条文", $"{question} 构造 抗震"));
                break;
            case QueryIntent.Comparison:
                tasks.Add(new("comparison-sides", "分别取证", "分别检索各对象的直接规定", $"{question} 分别 规定"));
                tasks.Add(new("comparison-boundary", "差异边界", "核对适用条件、例外和优先关系", $"{question} 适用 条件 区别"));
                break;
            default:
                tasks.Add(new("related-rule", "关联条文", "补充同主题的定义、条件和引用条文", $"{question} 条件 规定"));
                break;
        }
        AddDomainCoverage(tasks, question);
        var engineeringPlan = EngineeringQuestionPlanner.Build(question);
        foreach (var branch in engineeringPlan.Branches)
        {
            if (tasks.Any(item => string.Equals(item.Id, branch.Id, StringComparison.Ordinal))) continue;
            tasks.Add(new(
                branch.Id,
                branch.Label,
                branch.Purpose,
                branch.RetrievalQuery));
        }
        return tasks;
    }

    // Every explanatory or design question needs more than a lexical match.
    // These are generic proof obligations, not a hand-written catalogue of
    // individual structural topics. Domain planners add specialised branches
    // later, while these keep definition, threshold tables and exceptions from
    // silently disappearing on unfamiliar subjects.
    private static void AddUniversalCoverage(List<EvidenceRetrievalTask> tasks, string question)
    {
        tasks.Add(new(
            "universal-scope",
            "\u5b9a\u4e49\u4e0e\u9002\u7528\u8303\u56f4",
            "\u6838\u5bf9\u5bf9\u8c61\u3001\u7cfb\u4f53\u3001\u9002\u7528\u8303\u56f4\u548c\u76f8\u8fd1\u6982\u5ff5\u7684\u533a\u522b",
            $"{question} \u5b9a\u4e49 \u9002\u7528 \u5bf9\u8c61 \u8303\u56f4 \u533a\u522b"));
        tasks.Add(new(
            "universal-conditions",
            "\u5224\u5b9a\u6761\u4ef6\u4e0e\u6307\u6807",
            "\u6838\u5bf9\u89e6\u53d1\u6761\u4ef6\u3001\u53c2\u6570\u3001\u9650\u503c\u53ca\u5176\u7ec4\u5408",
            $"{question} \u5224\u5b9a \u6761\u4ef6 \u6307\u6807 \u9650\u503c \u53c2\u6570"));
        tasks.Add(new(
            "universal-table",
            "\u5224\u5b9a\u8868\u4e0e\u8868\u6ce8",
            "\u5bf9\u4efb\u4f55\u6d89\u53ca\u7b49\u7ea7\u3001\u9608\u503c\u3001\u7cfb\u6570\u6216\u53d6\u503c\u7684\u95ee\u9898\u5f3a\u5236\u67e5\u627e\u5b8c\u6574\u8868\u683c\u3001\u8868\u5934\u548c\u8868\u6ce8",
            $"{question} \u5224\u5b9a \u8868 \u8868\u6ce8 \u7b49\u7ea7 \u9608\u503c \u7cfb\u6570 \u53c2\u6570"));
        tasks.Add(new(
            "universal-boundary",
            "\u4f8b\u5916\u4e0e\u5173\u8054\u89c4\u5b9a",
            "\u6838\u5bf9\u4f8b\u5916\u3001\u8f6c\u5f15\u3001\u6784\u9020\u53ca\u8ba1\u7b97\u524d\u63d0",
            $"{question} \u4f8b\u5916 \u8f6c\u5f15 \u6784\u9020 \u8ba1\u7b97 \u524d\u63d0"));
    }

    private static void AddDomainCoverage(List<EvidenceRetrievalTask> tasks, string question)
    {
        if (Contains(question, "荷载", "风", "雪", "屋面", "楼面", "吊车"))
        {
            tasks.Add(new("load-actions", "作用类别", "覆盖永久、可变、环境及设备/检修作用", $"{question} 恒载 活载 风 雪 设备 检修"));
            tasks.Add(new("load-combination", "组合与折减", "覆盖组合值、分项系数、折减与不利组合", $"{question} 荷载组合 分项系数 组合值 折减"));
        }
        if (Contains(question, "梁", "柱", "板", "墙", "构件", "钢结构", "混凝土"))
        {
            tasks.Add(new("member-limit", "构件验算", "覆盖承载力、正常使用、构造和耐久要求", $"{question} 承载力 挠度 裂缝 构造 耐久"));
            tasks.Add(new("member-seismic", "连接与抗震", "覆盖连接、锚固、抗震等级和延性构造", $"{question} 连接 锚固 抗震 等级"));
        }
        if (Contains(question, "基础", "地基", "桩", "地下水", "抗浮"))
        {
            tasks.Add(new("foundation-capacity", "地基承载与变形", "覆盖承载力、变形、稳定及相邻影响", $"{question} 承载力 变形 稳定 沉降"));
            tasks.Add(new("foundation-water", "水与施工条件", "覆盖地下水、抗浮、施工阶段与不利工况", $"{question} 地下水 抗浮 施工 工况"));
        }
        if (Contains(question, "抗震", "地震", "设防", "震型", "场地"))
        {
            tasks.Add(new("seismic-input", "抗震输入", "覆盖设防目标、场地、分组和结构体系", $"{question} 设防 场地 分组 体系"));
            tasks.Add(new("seismic-detail", "抗震细部", "覆盖规则性、构造等级、连接及非结构构件", $"{question} 规则性 构造等级 连接 非结构"));
        }
    }

    private static bool Contains(string value, params string[] terms) =>
        terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));
}
