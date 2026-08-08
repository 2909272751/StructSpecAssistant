using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

/// <summary>
/// Builds a discipline-aware calculation-note outline before retrieval and answer
/// generation. The outline is deliberately local and deterministic so broad
/// questions still receive complete coverage when the provider is unavailable.
/// </summary>
public static partial class EngineeringQuestionPlanner
{
    public static EngineeringQuestionPlan Build(string question)
    {
        var normalized = Regex.Replace(question.Trim(), @"\s+", " ");
        var subjectQuestion = normalized.Split("项目已知条件：", 2, StringSplitOptions.TrimEntries)[0];
        if (Contains(subjectQuestion, "梁"))
            return BuildBeamPlan(subjectQuestion, normalized);
        if (Contains(subjectQuestion, "柱", "墙", "板", "构件"))
            return BuildMemberPlan(subjectQuestion);
        if (Contains(subjectQuestion, "荷载", "作用", "风", "雪", "楼面", "屋面"))
            return BuildLoadPlan(subjectQuestion);
        if (Contains(subjectQuestion, "基础", "地基", "桩", "抗浮"))
            return BuildFoundationPlan(subjectQuestion);
        if (Contains(subjectQuestion, "抗震", "地震", "设防"))
            return BuildSeismicPlan(subjectQuestion);
        if (Contains(subjectQuestion, "连接", "节点", "锚固", "焊缝", "螺栓"))
            return BuildConnectionPlan(subjectQuestion);
        return BuildGeneralPlan(normalized);
    }

    private static EngineeringQuestionPlan BuildBeamPlan(string question, string availableInputs)
    {
        var namedTypes = new[]
        {
            "悬臂梁", "框架梁", "连梁", "转换梁", "深梁", "钢梁", "组合梁",
            "预应力梁", "简支梁", "连续梁", "次梁", "主梁"
        }.Where(type => question.Contains(type, StringComparison.OrdinalIgnoreCase)).ToList();
        var specificity = namedTypes.Count > 0
            ? QuestionSpecificity.Specific
            : IsBareSubject(question, "梁") ? QuestionSpecificity.Broad : QuestionSpecificity.Scoped;
        var subject = namedTypes.FirstOrDefault() ?? "梁";
        var branches = new List<EngineeringDesignBranch>();
        if (specificity == QuestionSpecificity.Broad)
        {
            branches.Add(new(
                "beam-types",
                "梁类型与适用体系",
                "区分材料、受力体系和特殊梁，避免把某一种梁的规定套用于全部梁",
                "混凝土梁 钢梁 组合梁 预应力梁 框架梁 悬臂梁 连梁 深梁 转换梁 适用"));
        }
        branches.AddRange(
        [
            new("beam-inputs", "设计输入与计算模型", "覆盖支承、跨度、截面、材料、荷载路径和计算简图",
                $"{subject} 支承 跨度 截面 材料 荷载 计算简图"),
            new("beam-actions", "作用与组合", "覆盖永久、可变、风、地震、温度、施工和偶然作用及其组合",
                $"{subject} 荷载 作用 组合 地震 温度 施工"),
            new("beam-uls", "承载能力极限状态", "覆盖正截面、斜截面、扭转、局部承压和稳定验算",
                $"{subject} 正截面 斜截面 受弯 受剪 扭转 承压 稳定 公式", true),
            new("beam-sls", "正常使用极限状态", "覆盖挠度、裂缝、变形、振动及舒适度",
                $"{subject} 挠度 裂缝 变形 振动 公式", true),
            new("beam-seismic", "抗震分支", "分别覆盖非抗震及不同抗震等级下的内力调整、延性和构造差异",
                $"{subject} 非抗震 一级 二级 三级 四级 抗震 内力调整 延性"),
            new("beam-detail", "配筋、连接与锚固", "覆盖纵筋、箍筋、加密区、节点、锚固和截断要求",
                $"{subject} 纵筋 箍筋 配筋率 加密区 节点 锚固 截断"),
            new("beam-durability", "耐久、防火与施工", "覆盖保护层、裂缝环境、防火、施工阶段和质量控制",
                $"{subject} 耐久 保护层 防火 施工 质量")
        ]);
        if (subject == "悬臂梁")
        {
            branches.Insert(3, new(
                "cantilever-special",
                "悬臂专项作用与构造",
                "核查竖向地震、端部集中作用、上部受拉钢筋、支座锚固及长期挠度",
                "悬臂梁 竖向地震 集中荷载 上部钢筋 支座锚固 长期挠度",
                true));
        }

        var missing = new List<string>();
        if (!Contains(availableInputs, "混凝土", "钢", "组合", "预应力")) missing.Add("材料及梁类型");
        if (!Contains(availableInputs, "框架", "悬臂", "连梁", "转换", "深梁", "简支", "连续")) missing.Add("结构体系和支承形式");
        if (!Contains(availableInputs, "跨度", "跨", "截面")) missing.Add("跨度、截面及支承条件");
        if (!Contains(availableInputs, "一级", "二级", "三级", "四级", "非抗震")) missing.Add("抗震等级、设防烈度及场地条件");
        if (!Contains(availableInputs, "荷载", "内力", "弯矩", "剪力")) missing.Add("荷载、作用组合或控制内力");
        if (!NumberRegex().IsMatch(availableInputs)) missing.Add("材料强度和设计参数");

        var refinements = new[]
        {
            "补充材料、梁类型和结构体系，例如“钢筋混凝土框架悬臂梁”。",
            "补充跨度、截面、材料强度、荷载或控制内力。",
            "补充设防烈度、抗震等级和是否存在等级调整。"
        };
        return new(
            subject,
            EngineeringQuestionDomain.MemberDesign,
            specificity,
            branches,
            missing.Distinct(StringComparer.Ordinal).ToList(),
            refinements,
            true,
            specificity == QuestionSpecificity.Broad
                ? "问题对象较宽，将按梁类型、极限状态、抗震等级和构造分支形成通用设计路线。"
                : $"将按{subject}的计算模型、作用组合、承载力、正常使用、抗震和构造形成核查路线。");
    }

    private static EngineeringQuestionPlan BuildMemberPlan(string question)
    {
        var subject = FirstContained(question, "柱", "墙", "板", "构件") ?? "结构构件";
        return new(
            subject,
            EngineeringQuestionDomain.MemberDesign,
            IsBareSubject(question, subject) ? QuestionSpecificity.Broad : QuestionSpecificity.Scoped,
            [
                new("member-system", "类型与受力体系", "区分材料、体系和构件类别", $"{subject} 类型 材料 体系 受力"),
                new("member-actions", "作用与计算模型", "确定计算简图、作用和组合", $"{subject} 计算模型 荷载 组合"),
                new("member-uls", "承载能力", "覆盖强度、稳定和连接验算", $"{subject} 承载力 强度 稳定 连接 公式", true),
                new("member-sls", "正常使用", "覆盖变形、裂缝和振动", $"{subject} 变形 裂缝 振动 公式", true),
                new("member-seismic", "抗震差异", "覆盖不同抗震等级和延性构造", $"{subject} 非抗震 一级 二级 三级 四级 抗震"),
                new("member-detail", "构造与耐久", "覆盖配筋、锚固、保护和施工", $"{subject} 构造 配筋 锚固 耐久 施工")
            ],
            ["构件材料与具体类型", "计算简图和作用", "抗震等级", "截面与材料参数"],
            ["补充构件材料、类型和结构体系。", "补充截面、材料和作用。", "补充设防及抗震等级。"],
            true,
            $"将按{subject}类型、作用、极限状态、抗震和构造形成通用设计路线。");
    }

    private static EngineeringQuestionPlan BuildLoadPlan(string question) =>
        new(
            "作用与荷载",
            EngineeringQuestionDomain.LoadDesign,
            QuestionSpecificity.Scoped,
            [
                new("load-source", "作用识别", "覆盖永久、可变、环境、设备、检修、施工和偶然作用", $"{question} 永久 可变 风 雪 温度 设备 检修 施工 偶然"),
                new("load-value", "代表值与参数", "覆盖标准值、组合值、频遇值、准永久值和动力系数", $"{question} 标准值 组合值 频遇值 准永久值 动力系数"),
                new("load-combination", "设计状况与组合", "覆盖持久、短暂、偶然、地震设计状况及极限状态组合", $"{question} 承载能力 正常使用 荷载组合 分项系数"),
                new("load-transfer", "作用范围与传递", "覆盖从面荷载到构件内力的传递和不利布置", $"{question} 荷载传递 不利布置 从属面积 折减"),
                new("load-special", "特殊与局部工况", "覆盖积水、检修、设备、吊装和局部集中作用", $"{question} 积水 检修 设备 吊装 集中荷载")
            ],
            ["建筑或构件用途", "工程所在地和环境参数", "设计状况", "荷载作用范围"],
            ["补充建筑用途和具体部位。", "补充工程所在地及环境参数。", "说明需要标准值、组合值还是构件设计内力。"],
            true,
            "将从作用识别、代表值、组合、传递和特殊工况形成完整荷载路线。");

    private static EngineeringQuestionPlan BuildFoundationPlan(string question) =>
        new(
            "地基基础",
            EngineeringQuestionDomain.FoundationDesign,
            QuestionSpecificity.Scoped,
            [
                new("foundation-type", "基础类型与地质条件", "区分天然地基、桩基、筏板和复合地基", $"{question} 天然地基 桩基 筏板 复合地基 地质"),
                new("foundation-actions", "作用与组合", "覆盖上部作用、地下水、浮力和施工阶段", $"{question} 荷载组合 地下水 浮力 施工"),
                new("foundation-capacity", "承载与稳定", "覆盖地基承载、基础强度、抗滑、抗倾覆和抗浮", $"{question} 承载力 抗滑 抗倾覆 抗浮 公式", true),
                new("foundation-deformation", "变形与相互作用", "覆盖沉降、差异沉降和共同作用", $"{question} 沉降 差异沉降 共同作用 公式", true),
                new("foundation-detail", "构造、耐久与施工", "覆盖配筋、防水、腐蚀和施工监测", $"{question} 配筋 防水 耐久 施工 监测")
            ],
            ["基础类型和地质参数", "地下水条件", "上部结构作用", "允许变形标准"],
            ["补充基础形式和勘察参数。", "补充地下水位及抗浮设计水位。", "补充柱墙反力或基础作用组合。"],
            true,
            "将按基础类型、作用、承载稳定、变形和施工构造形成设计路线。");

    private static EngineeringQuestionPlan BuildSeismicPlan(string question) =>
        new(
            "抗震设计",
            EngineeringQuestionDomain.SeismicDesign,
            QuestionSpecificity.Scoped,
            [
                new("seismic-input", "设防输入", "覆盖设防类别、烈度、加速度、分组和场地", $"{question} 设防类别 烈度 加速度 分组 场地"),
                new("seismic-system", "结构体系与规则性", "覆盖体系适用高度、规则性和抗震等级", $"{question} 结构体系 适用高度 规则性 抗震等级"),
                new("seismic-analysis", "分析方法与作用", "覆盖地震作用、分析模型和竖向地震", $"{question} 地震作用 分析方法 竖向地震"),
                new("seismic-adjust", "内力调整与验算", "覆盖强柱弱梁、强剪弱弯和承载力调整", $"{question} 内力调整 强柱弱梁 强剪弱弯 承载力"),
                new("seismic-detail", "延性与构造", "覆盖构造措施、节点、锚固和非结构构件", $"{question} 延性 构造 节点 锚固 非结构")
            ],
            ["设防类别、烈度和设计基本地震加速度", "场地类别及设计地震分组", "结构体系与高度", "抗震等级"],
            ["补充设防烈度、加速度和场地条件。", "补充结构体系、建筑高度和规则性。", "补充构件抗震等级及是否调整。"],
            true,
            "将按设防输入、体系、分析、内力调整和延性构造形成抗震路线。");

    private static EngineeringQuestionPlan BuildConnectionPlan(string question) =>
        new(
            "连接与节点",
            EngineeringQuestionDomain.ConnectionDesign,
            QuestionSpecificity.Scoped,
            [
                new("connection-type", "连接类型与传力", "明确连接形式、传力路径和边界条件", $"{question} 连接形式 传力 边界"),
                new("connection-capacity", "承载能力", "覆盖连接件、母材和局部破坏模式", $"{question} 承载力 破坏模式 公式", true),
                new("connection-seismic", "抗震与延性", "覆盖抗震等级、延性和强连接要求", $"{question} 抗震 延性 强连接"),
                new("connection-detail", "构造与施工", "覆盖间距、边距、锚固、焊接和质量检验", $"{question} 间距 边距 锚固 焊接 施工 检验")
            ],
            ["材料和连接形式", "作用与传力路径", "抗震等级", "施工及质量等级"],
            ["补充两侧构件材料和连接形式。", "补充内力及控制组合。", "补充抗震和施工质量条件。"],
            true,
            "将按连接类型、承载、抗震延性和施工构造形成设计路线。");

    private static EngineeringQuestionPlan BuildGeneralPlan(string question) =>
        new(
            string.IsNullOrWhiteSpace(question) ? "结构设计问题" : question,
            EngineeringQuestionDomain.General,
            QuestionSpecificity.Scoped,
            [
                new("general-scope", "对象与适用范围", "明确工程对象、材料、体系和适用规范", $"{question} 适用范围 对象 材料 体系"),
                new("general-actions", "设计输入与工况", "明确作用、环境、设计状况和控制条件", $"{question} 荷载 作用 环境 工况"),
                new("general-limit", "极限状态与计算", "覆盖承载能力和正常使用要求", $"{question} 承载力 正常使用 公式", true),
                new("general-detail", "构造、耐久与施工", "覆盖构造、耐久、防火和施工", $"{question} 构造 耐久 防火 施工")
            ],
            ["工程对象和材料", "结构体系与设计状况", "控制作用或目标"],
            ["补充具体工程对象和材料。", "说明需要计算、构造还是方案核查。", "补充主要工况和已有设计参数。"],
            true,
            "将先明确对象与工况，再按极限状态、构造和适用条件组织依据。");

    private static bool IsBareSubject(string question, string subject)
    {
        var compact = Regex.Replace(question, @"[\s，。？！、：:；;（）()]", string.Empty);
        return compact.Length <= subject.Length + 6 ||
               compact is "梁怎么设计" or "梁如何设计" or "梁设计" or "梁的设计";
    }

    private static string? FirstContained(string value, params string[] terms) =>
        terms.FirstOrDefault(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static bool Contains(string value, params string[] terms) =>
        terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

    [GeneratedRegex(@"\d+(?:\.\d+)?")]
    private static partial Regex NumberRegex();
}
