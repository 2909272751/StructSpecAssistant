using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class DirectChatHtmlRendererTests
{
    private static CitationAddress AddressFor(string standard, string clause, string sourcePath, string anchor) => new(
        standard, standard, clause, "test-reader.html", sourcePath, anchor,
        ReaderSourceRole.MainText, 1, CitationState.Resolved, "test");

    private static CitationResolution Resolved(string raw, string clause = "6.3.3", string sub = "2") => new(
        new CitationRef(raw, "混凝土结构设计规范", "GB 50010", clause, sub),
        CitationState.Resolved,
        "content/混规/6.htm",
        "c6_3_3",
        [],
        new CitationAddress(
            "混凝土结构设计规范",
            "混凝土结构设计规范",
            clause,
            "test-reader.html",
            "content/混规/6.htm",
            "c6_3_3",
            ReaderSourceRole.MainText,
            1,
            CitationState.Resolved,
            "test"));

    private static CitationResolution Possible(string raw) => new(
        new CitationRef(raw, "建筑抗震设计规范", "GB 50011", "6.3.3", null),
        CitationState.Possible,
        null,
        null,
        [new CitationCandidate("建筑抗震设计规范", "6.3.3", "content/抗规/6.htm", "c6_3_3", 0.9)]);

    [Fact]
    public void InlineMathBecomesKatexSpanWithJsonEncodedLatex()
    {
        var html = DirectChatHtmlRenderer.Render(@"应力 \(\sigma = F/A\) 应满足要求。", []);
        Assert.Contains(@"<span class=""math-inline"" data-latex=""&quot;\\sigma = F/A&quot;""></span>", html, StringComparison.Ordinal);
        Assert.Contains("""katex.render(latex, el""", html, StringComparison.Ordinal);
    }

    [Fact]
    public void BlockMathBecomesKatexDivWithoutParagraphWrapper()
    {
        var html = DirectChatHtmlRenderer.Render("根据公式：\n\n\\[f = \\frac{M}{W}\\]\n\n即可验算。", []);
        Assert.Contains(@"<div class=""math-block"" data-latex=""&quot;f = \\frac{M}{W}&quot;""></div>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<p><div class=\"math-block\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownTableBecomesHtmlTableWithRenderedCells()
    {
        var html = DirectChatHtmlRenderer.Render(
            "| 参数 | 取值 |\n| --- | --- |\n| 混凝土 | \\(f_c\\) |",
            []);
        Assert.Contains("<table>", html, StringComparison.Ordinal);
        Assert.Contains("<thead><tr><th>参数</th><th>取值</th></tr></thead>", html, StringComparison.Ordinal);
        Assert.Contains("<tr><td>混凝土</td><td>", html, StringComparison.Ordinal);
        Assert.Contains("class=\"math-inline\" data-latex=\"&quot;f_c&quot;\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvedCitationBecomesControlledLinkWithStableIndex()
    {
        var raw = "[[NORM_REF|混凝土结构设计规范|6.3.3|2]]";
        var html = DirectChatHtmlRenderer.Render($"要求见{raw}的规定。", [Resolved(raw)]);
        Assert.Contains("""<a class="citation-link" href="structspec-ref://0">《混凝土结构设计规范》 GB 50010 第 6.3.3 条 第 2 款</a>""", html, StringComparison.Ordinal);
        Assert.DoesNotContain(raw, html, StringComparison.Ordinal);
    }

    [Fact]
    public void UnmatchedCitationRendersPendingText()
    {
        var raw = "[[NORM_REF|不存在的规范|9.9.9]]";
        var html = DirectChatHtmlRenderer.Render($"依据{raw}执行。", []);
        // 未解析引用保留可读身份/位置标签（SPEC：不退回通用“（引用待定位）”占位符）。
        Assert.Contains("<span class=\"citation-pending\">《不存在的规范》 第 9.9.9 条（待定位）</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("structspec-ref://", html, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedCombinedLocationRendersReadablePendingLabel()
    {
        var raw = "[[NORM_REF|混凝土结构设计规范|6.4.5、6.4.6]]";
        var html = DirectChatHtmlRenderer.Render($"按{raw}执行。", []);
        // 畸形组合位置可读显示（保留原始位置），绝不生成可点击链接。
        Assert.Contains("<span class=\"citation-pending\">《混凝土结构设计规范》 第 6.4.5、6.4.6 条（待定位）</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("structspec-ref://", html, StringComparison.Ordinal);
    }

    [Fact]
    public void PossibleCitationRemainsNonClickableUntilAnExactAddressExists()
    {
        var raw = "[[NORM_REF|建筑抗震设计规范|6.3.3]]";
        var html = DirectChatHtmlRenderer.Render($"按{raw}执行。", [Possible(raw)]);
        Assert.Contains("《建筑抗震设计规范》 GB 50011 第 6.3.3 条（可能对应，请核对）", html, StringComparison.Ordinal);
        Assert.DoesNotContain("structspec-ref://", html, StringComparison.Ordinal);
    }

    [Fact]
    public void FormattingDifferenceNeverBindsSameClauseNumberToAnotherStandard()
    {
        var foundationRaw = "[[NORM_REF|建筑地基基础设计规范|6.3.3|3]]";
        var seismicRaw = "[[NORM_REF|建筑抗震设计规范|6.3.3|3]]";
        var foundation = new CitationResolution(
            new CitationRef(foundationRaw, "建筑地基基础设计规范", null, "6.3.3", "3"),
            CitationState.Resolved, "content/建筑地基基础设计规范/6.html", "clause-6-3-3", [],
            AddressFor("建筑地基基础设计规范", "6.3.3", "content/建筑地基基础设计规范/6.html", "clause-6-3-3"));
        var seismic = new CitationResolution(
            new CitationRef(seismicRaw, "建筑抗震设计规范", null, "6.3.3", "3"),
            CitationState.Resolved, "content/建筑抗震设计规范/6.html", "clause-6-3-3", [],
            AddressFor("建筑抗震设计规范", "6.3.3", "content/建筑抗震设计规范/6.html", "clause-6-3-3"));

        // 最终文本经过模型流式输出/修复后可能增加空格，导致 Raw 不再逐字相等；
        // 回退配对仍必须先锁定规范身份，不能只凭相同条号取第一项。
        var html = DirectChatHtmlRenderer.Render(
            "依据[[ NORM_REF | 建筑抗震设计规范 | 6.3.3 | 3 ]]执行。",
            [foundation, seismic]);

        Assert.Contains("href=\"structspec-ref://1\"", html, StringComparison.Ordinal);
        Assert.Contains("《建筑抗震设计规范》 第 6.3.3 条 第 3 款", html, StringComparison.Ordinal);
        Assert.DoesNotContain("《建筑地基基础设计规范》", html, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvedWithoutNavigationTargetShowsPendingLabel()
    {
        var raw = "[[NORM_REF|混凝土结构设计规范|6.3.3|2]]";
        var resolution = new CitationResolution(
            new CitationRef(raw, "混凝土结构设计规范", "GB 50010", "6.3.3", "2"),
            CitationState.Resolved,
            null,
            null,
            []);
        var html = DirectChatHtmlRenderer.Render($"见{raw}。", [resolution]);
        Assert.Contains("《混凝土结构设计规范》 GB 50010 第 6.3.3 条 第 2 款（待定位）", html, StringComparison.Ordinal);
        Assert.DoesNotContain("structspec-ref://", html, StringComparison.Ordinal);
    }

    [Fact]
    public void DangerousHtmlFromModelIsEncodedNotInjected()
    {
        var html = DirectChatHtmlRenderer.Render("结论：<script>alert(1)</script><img src=x onerror=alert(2)>", []);
        Assert.DoesNotContain("<script>alert(1)</script>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", html, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html, StringComparison.Ordinal);
        Assert.Contains("&lt;img src=x onerror=alert(2)&gt;", html, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkBoldAndCodeAreConvertedWhileOtherTagsEncoded()
    {
        var html = DirectChatHtmlRenderer.Render("**重点**、<mark>已强调</mark>与 `M<sub>0</sub>` 取值。", []);
        Assert.Contains("<strong>重点</strong>", html, StringComparison.Ordinal);
        Assert.Contains("<mark>已强调</mark>", html, StringComparison.Ordinal);
        Assert.Contains("<code>M&lt;sub&gt;0&lt;/sub&gt;</code>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void HeadingsRulesAndListsRender()
    {
        var html = DirectChatHtmlRenderer.Render("""
            # 一级
            ## 二级
            ### 三级

            ---

            - 甲
            - 乙

            1. 第一
            2. 第二
            """, []);
        Assert.Contains("<h1>一级</h1>", html, StringComparison.Ordinal);
        Assert.Contains("<h2>二级</h2>", html, StringComparison.Ordinal);
        Assert.Contains("<h3>三级</h3>", html, StringComparison.Ordinal);
        Assert.Contains("<hr/>", html, StringComparison.Ordinal);
        Assert.Contains("<ul><li>甲</li><li>乙</li></ul>", html, StringComparison.Ordinal);
        Assert.Contains("<ol><li>第一</li><li>第二</li></ol>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void DocumentIncludesCspAndKatexBootstrap()
    {
        var html = DirectChatHtmlRenderer.Render("简单回答。", []);
        Assert.Contains("Content-Security-Policy", html, StringComparison.Ordinal);
        Assert.Contains("default-src 'none'", html, StringComparison.Ordinal);
        Assert.Contains("https://formula.local/katex.min.js", html, StringComparison.Ordinal);
        Assert.Contains("https://formula.local/katex.min.css", html, StringComparison.Ordinal);
        Assert.Contains("throwOnError: false", html, StringComparison.Ordinal);
        Assert.Contains("strict: 'ignore'", html, StringComparison.Ordinal);
        Assert.Contains("el.classList.contains('math-block')", html, StringComparison.Ordinal);
    }

    [Fact]
    public void PlainTextAmpersandsAndAnglesAreEncoded()
    {
        var html = DirectChatHtmlRenderer.Render("a < b && c > d", []);
        Assert.Contains("<p>a &lt; b &amp;&amp; c &gt; d</p>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void WholeSectionCitationRendersNaturalLabelWithHitCount()
    {
        var raw = "[[NORM_REF|建筑抗震设计规范|3.4|整节]]";
        var resolution = new CitationResolution(
            new CitationRef(raw, "建筑抗震设计规范", "GB 50011", "3.4", null, CitationGranularity.WholeSection),
            CitationState.Resolved,
            "content/抗规/3.htm",
            "c341",
            [
                new CitationCandidate("建筑抗震设计规范", "3.4.1", "content/抗规/3.htm", "c341", 1.0),
                new CitationCandidate("建筑抗震设计规范", "3.4.2", "content/抗规/3.htm", "c342", 1.0),
                new CitationCandidate("建筑抗震设计规范", "3.4.5", "content/抗规/3.htm", "c345", 1.0)
            ],
            AddressFor("建筑抗震设计规范", "3.4.1", "content/抗规/3.htm", "c341"));
        var html = DirectChatHtmlRenderer.Render($"第 3.4 节见{raw}。", [resolution]);
        Assert.Contains("""<a class="citation-link" href="structspec-ref://0">《建筑抗震设计规范》 GB 50011 第 3.4 节（共 3 条）</a>""", html, StringComparison.Ordinal);
        Assert.DoesNotContain(raw, html, StringComparison.Ordinal);
    }

    [Fact]
    public void ClauseRangeCitationRendersNaturalLabelWithHitCount()
    {
        var raw = "[[NORM_REF|建筑抗震设计规范|3.4.2-3.4.6|条文范围]]";
        var resolution = new CitationResolution(
            new CitationRef(raw, "建筑抗震设计规范", "GB 50011", "3.4.2-3.4.6", null, CitationGranularity.ClauseRange),
            CitationState.Resolved,
            "content/抗规/3.htm",
            "c342",
            Enumerable.Range(2, 5)
                .Select(number => new CitationCandidate("建筑抗震设计规范", $"3.4.{number}", "content/抗规/3.htm", $"c34{number}", 1.0))
                .ToList(),
            AddressFor("建筑抗震设计规范", "3.4.2", "content/抗规/3.htm", "c342"));
        var html = DirectChatHtmlRenderer.Render($"第 3.4.2～3.4.6 条见{raw}。", [resolution]);
        Assert.Contains("""<a class="citation-link" href="structspec-ref://0">《建筑抗震设计规范》 GB 50011 第 3.4.2～3.4.6 条（共 5 条）</a>""", html, StringComparison.Ordinal);
        Assert.DoesNotContain(raw, html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderBodyReturnsInnerBlocksWithoutDocumentSkeleton()
    {
        var html = DirectChatHtmlRenderer.RenderBody("# 标题\n\n正文内容。\n\n| A | B |\n| --- | --- |\n| 1 | 2 |", []);
        Assert.Contains("<h1>标题</h1>", html, StringComparison.Ordinal);
        Assert.Contains("<p>正文内容。</p>", html, StringComparison.Ordinal);
        Assert.Contains("<table>", html, StringComparison.Ordinal);
        // 正文注入只包含受控块，不包含文档骨架（供持久渲染页面注入 #answerHost）。
        Assert.DoesNotContain("<!doctype html>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<html", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("katex.min.js", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RenderBodyKeepsResolvedCitationLinkWhenInjected()
    {
        var raw = "[[NORM_REF|混凝土结构设计规范|6.3.3|2]]";
        var html = DirectChatHtmlRenderer.RenderBody($"见{raw}的规定。", [Resolved(raw)]);
        Assert.Contains("""<a class="citation-link" href="structspec-ref://0">《混凝土结构设计规范》 GB 50010 第 6.3.3 条 第 2 款</a>""", html, StringComparison.Ordinal);
        Assert.DoesNotContain(raw, html, StringComparison.Ordinal);
    }
}
