namespace StructSpecAssistant.Core;

/// <summary>
/// 稳定来源角色。数据库持久化使用 <see cref="SourceRoles.ToDbValue"/> 的稳定英文值，
/// 与枚举名一一对应，绝不随界面文案或目录名变化。
/// </summary>
public enum SourceRole
{
    /// <summary>规范正式正文（唯一默认参与检索与引用的角色）。</summary>
    Normative,
    /// <summary>条文说明 / 附条文说明等解释性内容。</summary>
    Explanation,
    /// <summary>修订说明、局部修订、修订条文。</summary>
    Revision,
    /// <summary>征求意见稿、草案等未定稿内容。</summary>
    Draft,
    /// <summary>已废止或历史版本的资料。</summary>
    Historical,
    /// <summary>无法可靠分类的页面，不得冒充正文。</summary>
    Unknown
}

public static class SourceRoles
{
    /// <summary>数据库持久化使用的稳定英文值。</summary>
    public static string ToDbValue(SourceRole role) => role switch
    {
        SourceRole.Normative => "Normative",
        SourceRole.Explanation => "Explanation",
        SourceRole.Revision => "Revision",
        SourceRole.Draft => "Draft",
        SourceRole.Historical => "Historical",
        _ => "Unknown"
    };

    /// <summary>解析数据库中的稳定英文值；未知或空值一律落到 Unknown。</summary>
    public static SourceRole ParseDbValue(string? value) => (value ?? string.Empty).Trim() switch
    {
        "Normative" => SourceRole.Normative,
        "Explanation" => SourceRole.Explanation,
        "Revision" => SourceRole.Revision,
        "Draft" => SourceRole.Draft,
        "Historical" => SourceRole.Historical,
        _ => SourceRole.Unknown
    };

    public static IReadOnlyList<SourceRole> AllRoles() =>
        [SourceRole.Normative, SourceRole.Explanation, SourceRole.Revision, SourceRole.Draft, SourceRole.Historical, SourceRole.Unknown];
}

/// <summary>
/// 控制哪些持久化来源角色参与检索 / BGE 候选 / 引用解析。
/// Unknown 永不进入允许列表：未分类记录不得冒充正文。
/// Revision / Draft / Historical 只有显式开关启用才纳入；Explanation 由独立开关控制，默认关闭。
/// </summary>
public sealed record SourceRoleFilter(
    bool IncludeExplanation = false,
    bool IncludeRevisionHistory = false)
{
    /// <summary>默认只允许正式正文。</summary>
    public static SourceRoleFilter Default { get; } = new();

    public IReadOnlyList<SourceRole> AllowedRoles
    {
        get
        {
            var roles = new List<SourceRole> { SourceRole.Normative };
            if (IncludeExplanation) roles.Add(SourceRole.Explanation);
            if (IncludeRevisionHistory) roles.AddRange([SourceRole.Revision, SourceRole.Draft, SourceRole.Historical]);
            return roles;
        }
    }

    /// <summary>SQL IN 列表片段，由内部枚举常量构造（不接收用户输入，无注入面）。</summary>
    public string SqlInClause => string.Join(",", AllowedRoles.Select(role => $"'{SourceRoles.ToDbValue(role)}'"));
}
