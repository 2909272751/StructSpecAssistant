namespace StructSpecAssistant.Core;

/// <summary>
/// 只读 reader source 目录中的来源角色（确定性保守分类）：
/// 普通规范正文 = <see cref="MainText"/>；条文说明类 = <see cref="Commentary"/>；
/// 修订/征求意见类 = <see cref="Revision"/>；目录类 = <see cref="Contents"/>；
/// 无法可靠分类 = <see cref="Unknown"/>（绝不假装 MainText）。
/// </summary>
public enum ReaderSourceRole
{
    /// <summary>规范正式正文条文（命令式规范文本）。</summary>
    MainText,
    /// <summary>条文说明 / 附条文说明等解释性内容。</summary>
    Commentary,
    /// <summary>修订说明、局部修订、征求意见稿、送审稿等未定稿/修订内容。</summary>
    Revision,
    /// <summary>目录、总目录、检索类页面。</summary>
    Contents,
    /// <summary>无法可靠分类的页面，不得冒充正文。</summary>
    Unknown
}

/// <summary>ReaderSourceRole 的确定性排序（SPEC 规则 4/5：MainText 优先于
/// Commentary 优先于 Unknown 优先于 Revision 优先于 Contents；同角色按自然页序）。</summary>
public static class ReaderSourceRoles
{
    /// <summary>角色优先级：值越小越优先（0=MainText … 4=Contents）。</summary>
    public static int Rank(ReaderSourceRole role) => role switch
    {
        ReaderSourceRole.MainText => 0,
        ReaderSourceRole.Commentary => 1,
        ReaderSourceRole.Unknown => 2,
        ReaderSourceRole.Revision => 3,
        ReaderSourceRole.Contents => 4,
        _ => 2
    };

    public static string Describe(ReaderSourceRole role) => role switch
    {
        ReaderSourceRole.MainText => "MainText",
        ReaderSourceRole.Commentary => "Commentary",
        ReaderSourceRole.Revision => "Revision",
        ReaderSourceRole.Contents => "Contents",
        _ => "Unknown"
    };
}

/// <summary>
/// 内部不可变引用地址：一条已解析规范引用打开时必须使用的精确 reader 文档地址。
/// 渲染器/阅读器只消费该地址，不得在点击时按名称/条号重新匹配或重新搜索。
/// 每个字段都在构建 reader source 目录时从解码后的 HTML 元数据派生。
/// </summary>
/// <param name="StandardKey">canonical 标准键：解码后的 data-source 第一层文件夹。</param>
/// <param name="StandardName">显示标准名（解码后的 reader title）。</param>
/// <param name="ClauseNo">该地址对应的规范化条号（范围核对与诊断用）。</param>
/// <param name="CacheFileName">reader-cache 中恰好承载该 data-source 的 html 文件名。</param>
/// <param name="SourcePath">精确解码后的原始 SourcePath（content/…/xxx.html）。</param>
/// <param name="Anchor">精确锚点（不含 rNN- 页前缀；gotoSource 会自动补回页前缀）。</param>
/// <param name="SourceRole">该来源的角色（MainText/Commentary/Revision/Contents/Unknown）。</param>
/// <param name="NaturalOrder">来源自然页序（编译文档中的页面序号，越小越靠前）。</param>
/// <param name="State">解析三态（Resolved/Possible/Pending），由 resolver 最终判定。</param>
/// <param name="Diagnostic">解析状态与原因说明（不得静默成功）。</param>
public sealed record CitationAddress(
    string StandardKey,
    string StandardName,
    string ClauseNo,
    string CacheFileName,
    string SourcePath,
    string Anchor,
    ReaderSourceRole SourceRole,
    int NaturalOrder,
    CitationState State,
    string Diagnostic);
