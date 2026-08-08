using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class CitationProtocolTests
{
    [Fact]
    public void StableMarkupParsesStandardClauseAndSubItem()
    {
        var text = "梁端底面和顶面纵向受力钢筋的配筋率应符合[[NORM_REF|建筑抗震设计规范|6.3.3|2]]的规定。";
        var refs = CitationProtocolParser.ParseDistinct(text);

        var single = Assert.Single(refs);
        Assert.Equal("建筑抗震设计规范", single.StandardName);
        Assert.Equal("6.3.3", single.ClauseNo);
        Assert.Equal("2", single.SubItem);
        Assert.Null(single.StandardCode); // 名称中未含编号时不为空标准编号伪造
    }

    [Fact]
    public void StableMarkupWithoutSubItem_ParsesRenderedChatFormat()
    {
        var text = "根据 [[NORM_REF|混凝土结构设计规范 GB50010-2010（2015年版）|8.4.2]]：不得采用绑扎搭接。";
        var single = Assert.Single(CitationProtocolParser.ParseDistinct(text));

        Assert.Equal("混凝土结构设计规范 GB50010-2010（2015年版）", single.StandardName);
        Assert.Equal("GB50010-2010", single.StandardCode);
        Assert.Equal("8.4.2", single.ClauseNo);
        Assert.Null(single.SubItem);
    }

    [Fact]
    public void PlainChineseReferenceResolvesNearestStandard()
    {
        var text = "根据《建筑抗震设计规范》GB 50011—2010（2016年版）第 6.3.3 条第 2 款的规定，应提高配筋率。";
        var refs = CitationProtocolParser.ParseDistinct(text);

        var single = Assert.Single(refs);
        Assert.Equal("建筑抗震设计规范", single.StandardName);
        Assert.Equal("6.3.3", single.ClauseNo);
        Assert.Equal("2", single.SubItem);
        Assert.Equal("GB50011", single.StandardCode);
    }

    [Fact]
    public void TableAndFormulaReferencesAreExtracted()
    {
        var text = "楼面活荷载标准值见《建筑结构荷载规范》表 5.1.1；承载力验算按式（6.3.3-1）。";
        var refs = CitationProtocolParser.ParseDistinct(text);

        Assert.Contains(refs, item => item.ClauseNo == "5.1.1" && item.StandardName == "建筑结构荷载规范");
        Assert.Contains(refs, item => item.ClauseNo == "6.3.3-1");
    }

    [Fact]
    public void ReferenceWithoutStandardOrClauseIsPendingSafe()
    {
        var text = "本工程按抗震设防要求执行。"; // 无条号、无标准引用
        var refs = CitationProtocolParser.ParseDistinct(text);
        Assert.Empty(refs);
    }

    [Fact]
    public void DuplicateReferencesAreDeduplicated()
    {
        var text = "按[[NORM_REF|建筑抗震设计规范|6.3.3|2]]和[[NORM_REF|建筑抗震设计规范|6.3.3|2]]执行。";
        var refs = CitationProtocolParser.ParseDistinct(text);
        Assert.Single(refs);
    }

    [Fact]
    public void MixedMarkupAndPlainAreCombined()
    {
        var text = "[[NORM_REF|混凝土结构设计规范|8.5.1|1]]，另见《混凝土结构设计规范》第 8.5.1 条。";
        var refs = CitationProtocolParser.ParseDistinct(text);
        Assert.Contains(refs, item => item.ClauseNo == "8.5.1");
    }

    [Fact]
    public void VariantWithCodeFirstParses()
    {
        // 容错模型变体：编号在前、名称居中、位置在第三字段，末位为占位说明。
        var text = "配筋率应满足[[GB50011-2010|建筑抗震设计规范|6.4.5|条号待定位]]的规定。";
        var refs = CitationProtocolParser.ParseDistinct(text);

        var single = Assert.Single(refs);
        Assert.Equal("建筑抗震设计规范", single.StandardName);
        Assert.Equal("GB50011-2010", single.StandardCode);
        Assert.Equal("6.4.5", single.ClauseNo);
        Assert.Null(single.SubItem); // “条号待定位”非款号，不当作子项
    }

    [Fact]
    public void VariantWithNameAndCodeOrderSwappedParses()
    {
        // 名称与编号顺序互换：名称在前、编号在后。
        var text = "按[[建筑抗震设计规范|GB50011-2010|6.3.3|2]]执行。";
        var refs = CitationProtocolParser.ParseDistinct(text);

        var single = Assert.Single(refs);
        Assert.Equal("建筑抗震设计规范", single.StandardName);
        Assert.Equal("GB50011-2010", single.StandardCode);
        Assert.Equal("6.3.3", single.ClauseNo);
        Assert.Equal("2", single.SubItem);
    }

    [Fact]
    public void VariantCodeAndClauseOnlyParses()
    {
        var text = "按[[GB50011|6.4.5]]执行。";
        var refs = CitationProtocolParser.ParseDistinct(text);

        var single = Assert.Single(refs);
        Assert.Null(single.StandardName);
        Assert.Equal("GB50011", single.StandardCode);
        Assert.Equal("6.4.5", single.ClauseNo);
    }

    [Fact]
    public void ArbitraryBracketedTextIsNotMistakenForCitation()
    {
        // 无规范编号/名称、无位置，不得被误判成规范引用。
        var refs = CitationProtocolParser.ParseDistinct("这是一段[[普通说明|没有编号]]文本。");
        Assert.Empty(refs);
    }

    [Fact]
    public void WholeSectionMarkupParsesGranularityInsteadOfSubItem()
    {
        var text = "按[[NORM_REF|建筑抗震设计规范|3.4|整节]]的规定执行。";
        var single = Assert.Single(CitationProtocolParser.ParseDistinct(text));

        Assert.Equal(CitationGranularity.WholeSection, single.Granularity);
        Assert.Equal("3.4", single.ClauseNo);
        Assert.Null(single.SubItem); // “整节”是粒度，不是款号
        Assert.Equal("建筑抗震设计规范", single.StandardName);
    }

    [Fact]
    public void ClauseRangeMarkupParsesGranularityAndNormalizesConnector()
    {
        // 中文波浪号连接输入必须归一化为半角短横线，供范围展开使用。
        var text = "按[[NORM_REF|建筑抗震设计规范|3.4.2～3.4.6|条文范围]]执行。";
        var single = Assert.Single(CitationProtocolParser.ParseDistinct(text));

        Assert.Equal(CitationGranularity.ClauseRange, single.Granularity);
        Assert.Equal("3.4.2-3.4.6", single.ClauseNo);
        Assert.Null(single.SubItem);
    }

    [Fact]
    public void OldSubItemMarkupStillParsesAsExactClause()
    {
        var text = "按[[NORM_REF|建筑抗震设计规范|6.3.3|第2款]]执行。";
        var single = Assert.Single(CitationProtocolParser.ParseDistinct(text));

        Assert.Equal(CitationGranularity.ExactClause, single.Granularity);
        Assert.Equal("2", single.SubItem); // 统一为款号本体，避免界面重复显示“第第2款款”
    }

    [Fact]
    public void ScopeResolutionStateLabelsExposeGranularityAndCompleteness()
    {
        var section = new CitationRef("raw", "规范", null, "3.4", null, CitationGranularity.WholeSection);
        var range = new CitationRef("raw", "规范", null, "3.4.2-3.4.6", null, CitationGranularity.ClauseRange);

        Assert.Equal("整节已定位", new CitationResolution(section, CitationState.Resolved, "p", "a", []).StateLabel);
        Assert.Equal("整节未完整定位", new CitationResolution(section, CitationState.Possible, null, null, []).StateLabel);
        Assert.Equal("范围已定位", new CitationResolution(range, CitationState.Resolved, "p", "a", []).StateLabel);
        Assert.Equal("范围未完整定位", new CitationResolution(range, CitationState.Possible, null, null, []).StateLabel);
    }

    [Fact]
    public void CombinedMalformedLocationInStableMarkupIsNotSilentlyNormalized()
    {
        // 位置字段含中文顿号分隔的多个位置：不得静默变成可查询的普通精确条号，
        // 保留原始可读文本（查询必不命中 → 待核实，渲染仍可读显示）。
        var text = "按[[NORM_REF|混凝土结构设计规范|6.4.5、6.4.6]]执行。";
        var single = Assert.Single(CitationProtocolParser.ParseDistinct(text));

        Assert.Equal("混凝土结构设计规范", single.StandardName);
        Assert.Equal(CitationGranularity.ExactClause, single.Granularity);
        Assert.Equal("6.4.5、6.4.6", single.ClauseNo); // 原文保留，绝不拆成 条号+款号
        Assert.Null(single.SubItem);
    }

    [Fact]
    public void VariantWithMultipleLocationsIsRejected()
    {
        // 容错变体中多个位置字段（6.4.5|6.4.6）不接纳，避免静默拆成 条号+款号。
        var refs = CitationProtocolParser.ParseDistinct("按[[混凝土结构设计规范|6.4.5|6.4.6]]执行。");
        Assert.Empty(refs);
    }

    [Fact]
    public void MalformedSectionLocationStaysPendingSafe()
    {
        // 整节粒度的畸形位置（“3.4、3.5”）不得当作整节解析，保留原文待核实。
        var text = "按[[NORM_REF|建筑抗震设计规范|3.4、3.5|整节]]执行。";
        var single = Assert.Single(CitationProtocolParser.ParseDistinct(text));

        Assert.Equal(CitationGranularity.ExactClause, single.Granularity);
        Assert.Equal("3.4、3.5", single.ClauseNo);
    }
}
