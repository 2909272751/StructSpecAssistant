using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

/// <summary>
/// 把直接聊天的最终答案渲染为可本地离线的 HTML：必要 Markdown 子集（标题、段落、
/// 有序/无序列表、粗体、mark、行内代码、表格、分隔线、换行）、行内/块级 LaTeX 占位符
/// 与规范引用占位符。数学与引用先抽取为不可碰撞占位符，再做块转换与 HTML 编码，
/// 最后恢复为受控 HTML —— 绝不把 AI 输出直接拼进 HTML。
///
/// 公式由内嵌 bootstrap 脚本调用本地 KaTeX（https://formula.local/katex.min.js）渲染；
/// KaTeX 失败时回退为可复制的原始 LaTeX 与错误提示，不空白、不闪退。
/// 引用以 structspec-ref://&lt;索引&gt; 形式输出稳定索引，索引即传入 resolutions 的下标，
/// UI 持有 resolutions 列表并负责把点击回调到现有 NavigateToSource。
/// </summary>
public static class DirectChatHtmlRenderer
{
    // 不可碰撞占位符：控制区私有使用字符 + 类型 + 序号。AI 文本中几乎不可能出现。
    private const char MarkerStart = '\uE000';
    private const char MarkerEnd = '\uE001';
    private const string BlockMarker = "\uE000B";
    private const string InlineMarker = "\uE000I";
    private const string RefMarker = "\uE000R";

    private static readonly Regex BlockMathPattern = new(
        @"\\\[([\s\S]*?)\\\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex InlineMathPattern = new(
        @"\\\(([\s\S]*?)\\\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CitationPattern = new(
        @"\[\[([^\[\]]+?)\]\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // 行内受控标记：粗体 / 行内代码 / mark / 数学占位符 / 引用占位符。
    // 普通文本一律 HTML 编码，未列入白名单的任何 <...> 都被转义为普通文本。
    private static readonly Regex InlineTokenPattern = new(
        @"(?<bold>\*\*(?<boldText>.+?)\*\*)|(?<code>`(?<codeText>[^`\n]+?)`)|(?<mark><mark>(?<markText>.*?)</mark>)|(?<math>\uE000(?<mathKind>[BI])(?<mathIndex>\d+)\uE001)|(?<ref>\uE000R(?<refIndex>\d+)\uE001)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex OrderedListPattern = new(
        @"^\d+[.、]\s",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BlockMathOnlyLine = new(
        @"^\s*" + BlockMarker + @"\d+" + MarkerEnd + @"\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private sealed class RenderContext(
        IReadOnlyList<string> blockLatex,
        IReadOnlyList<string> inlineLatex,
        IReadOnlyList<(string Raw, CitationResolution? Resolution, int ResolutionIndex)> references)
    {
        public IReadOnlyList<string> BlockLatex { get; } = blockLatex;
        public IReadOnlyList<string> InlineLatex { get; } = inlineLatex;
        public IReadOnlyList<(string Raw, CitationResolution? Resolution, int ResolutionIndex)> References { get; } = references;
    }

    /// <summary>渲染完整 HTML 文档（含 CSP、KaTeX 资源引用与内嵌 bootstrap 脚本）。</summary>
    public static string Render(string text, IReadOnlyList<CitationResolution> resolutions)
    {
        ArgumentNullException.ThrowIfNull(text);
        var (context, processed) = ExtractPlaceholders(text, resolutions);
        var body = RenderBlocks(context, processed);
        return BuildDocument(body);
    }

    /// <summary>
    /// 只渲染答案正文（不含 <c>&lt;!doctype&gt;</c>/head/CSP/KaTeX bootstrap 骨架），供持久化
    /// 渲染页面通过 WebMessage 注入 <c>#answerHost</c>。与 <see cref="Render"/> 共用同一套
    /// Markdown/表格/公式/引用管线，保证流式快照与最终排版使用完全相同的展示语义。
    /// </summary>
    public static string RenderBody(string text, IReadOnlyList<CitationResolution> resolutions)
    {
        ArgumentNullException.ThrowIfNull(text);
        var (context, processed) = ExtractPlaceholders(text, resolutions);
        return RenderBlocks(context, processed);
    }

    /// <summary>先抽取数学与引用占位符，返回渲染上下文与处理后的文本（不再含原始标记）。</summary>
    private static (RenderContext Context, string ProcessedText) ExtractPlaceholders(string text, IReadOnlyList<CitationResolution> resolutions)
    {
        var blockLatex = new List<string>();
        var index = 0;
        text = BlockMathPattern.Replace(text, match =>
        {
            blockLatex.Add(match.Groups[1].Value);
            return $"{BlockMarker}{index++}{MarkerEnd}";
        });

        var inlineLatex = new List<string>();
        index = 0;
        text = InlineMathPattern.Replace(text, match =>
        {
            inlineLatex.Add(match.Groups[1].Value);
            return $"{InlineMarker}{index++}{MarkerEnd}";
        });

        var references = new List<(string Raw, CitationResolution? Resolution, int ResolutionIndex)>();
        index = 0;
        text = CitationPattern.Replace(text, match =>
        {
            var (resolution, resolutionIndex) = FindResolution(resolutions, match.Value);
            references.Add((match.Value, resolution, resolutionIndex));
            return $"{RefMarker}{index++}{MarkerEnd}";
        });
        return (new RenderContext(blockLatex, inlineLatex, references), text);
    }

    private static string RenderBlocks(RenderContext context, string text)
    {
        var blocks = new StringBuilder();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length;)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
            {
                i++;
                continue;
            }

            // Markdown 表格：| ... | 行 + 分隔行。
            if (IsTableLine(lines[i]) && i + 1 < lines.Length && IsTableDivider(lines[i + 1]))
            {
                var rows = new List<string> { lines[i] };
                i += 2;
                while (i < lines.Length && IsTableLine(lines[i])) rows.Add(lines[i++]);
                blocks.Append(RenderTable(context, rows));
                continue;
            }

            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                blocks.Append("<h3>").Append(Inline(context, trimmed[4..])).Append("</h3>");
                i++;
                continue;
            }
            if (trimmed.StartsWith("## ", StringComparison.Ordinal))
            {
                blocks.Append("<h2>").Append(Inline(context, trimmed[3..])).Append("</h2>");
                i++;
                continue;
            }
            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                blocks.Append("<h1>").Append(Inline(context, trimmed[2..])).Append("</h1>");
                i++;
                continue;
            }

            if (trimmed is "---" or "***" or "___")
            {
                blocks.Append("<hr/>");
                i++;
                continue;
            }

            // 列表（连续同类型行合并为一个 ul/ol）。
            var ordered = IsOrderedListLine(trimmed);
            if (ordered || IsUnorderedListLine(trimmed))
            {
                blocks.Append(ordered ? "<ol>" : "<ul>");
                while (i < lines.Length)
                {
                    var current = lines[i].Trim();
                    if (ordered && IsOrderedListLine(current))
                    {
                        blocks.Append("<li>").Append(Inline(context, StripOrderedListMarker(current))).Append("</li>");
                        i++;
                        continue;
                    }
                    if (!ordered && IsUnorderedListLine(current))
                    {
                        blocks.Append("<li>").Append(Inline(context, current[2..])).Append("</li>");
                        i++;
                        continue;
                    }
                    break;
                }
                blocks.Append(ordered ? "</ol>" : "</ul>");
                continue;
            }

            // 块公式独立成行时输出块级容器，避免 <p> 内嵌 <div>。
            if (BlockMathOnlyLine.IsMatch(lines[i]))
            {
                blocks.Append(Inline(context, lines[i]));
                i++;
                continue;
            }

            blocks.Append("<p>").Append(Inline(context, lines[i])).Append("</p>");
            i++;
        }
        return blocks.ToString();
    }

    private static string RenderTable(RenderContext context, IReadOnlyList<string> rows)
    {
        var sb = new StringBuilder();
        sb.Append("<table>");
        for (var rowIndex = 0; rowIndex < rows.Count; rowIndex++)
        {
            var cells = rows[rowIndex].Trim().Trim('|')
                .Split('|')
                .Select(cell => cell.Trim())
                .ToList();
            sb.Append(rowIndex == 0 ? "<thead><tr>" : "<tr>");
            foreach (var cell in cells)
            {
                sb.Append(rowIndex == 0 ? "<th>" : "<td>");
                sb.Append(Inline(context, cell));
                sb.Append(rowIndex == 0 ? "</th>" : "</td>");
            }
            sb.Append(rowIndex == 0 ? "</tr></thead>" : "</tr>");
        }
        sb.Append("</table>");
        return sb.ToString();
    }

    /// <summary>行内解析：白名单标记转换为受控 HTML，其余文本全部 HTML 编码。</summary>
    private static string Inline(RenderContext context, string text)
    {
        if (text.Length == 0) return string.Empty;
        var sb = new StringBuilder();
        var position = 0;
        foreach (Match match in InlineTokenPattern.Matches(text))
        {
            if (match.Index > position) sb.Append(Escape(text[position..match.Index]));
            if (match.Groups["bold"].Success)
                sb.Append("<strong>").Append(Inline(context, match.Groups["boldText"].Value)).Append("</strong>");
            else if (match.Groups["code"].Success)
                sb.Append("<code>").Append(Escape(match.Groups["codeText"].Value)).Append("</code>");
            else if (match.Groups["mark"].Success)
                sb.Append("<mark>").Append(Inline(context, match.Groups["markText"].Value)).Append("</mark>");
            else if (match.Groups["math"].Success)
                sb.Append(MathElement(context, match.Groups["mathKind"].Value, match.Groups["mathIndex"].Value));
            else if (match.Groups["ref"].Success)
                sb.Append(ReferenceElement(context, match.Groups["refIndex"].Value));
            position = match.Index + match.Length;
        }
        if (position < text.Length) sb.Append(Escape(text[position..]));
        return sb.ToString();
    }

    /// <summary>数学占位符恢复为带 data-latex 的空容器，由 KaTeX 脚本填充。</summary>
    private static string MathElement(RenderContext context, string kind, string indexValue)
    {
        var index = int.Parse(indexValue, CultureInfo.InvariantCulture);
        var latex = kind == "B" ? context.BlockLatex[index] : context.InlineLatex[index];
        // data-latex 存 JSON 字符串：先 Json 序列化（转义引号/反斜杠/换行），再 HTML 属性编码。
        var encoded = Escape(JsonSerializer.Serialize(latex));
        return kind == "B"
            ? $"<div class=\"math-block\" data-latex=\"{encoded}\"></div>"
            : $"<span class=\"math-inline\" data-latex=\"{encoded}\"></span>";
    }

    /// <summary>引用占位符恢复为受控链接（structspec-ref://下标）或灰色占位文本。
    /// 未解析时从原始标记保留可读身份/位置标签，而不是退化为通用占位符。</summary>
    private static string ReferenceElement(RenderContext context, string indexValue)
    {
        var index = int.Parse(indexValue, CultureInfo.InvariantCulture);
        var (raw, resolution, resolutionIndex) = context.References[index];
        if (resolution is null || resolutionIndex < 0)
            return PendingElement(raw);
        var label = BuildCitationLabel(resolution.Ref, resolution);
        // A blue link is a promise that click navigation has an immutable reader
        // address. Legacy SQLite-only resolutions may still carry a source/anchor
        // pair, but they do not carry a cache-file identity and must not re-enter
        // the old name/clause fallback path.
        if (resolution.State == CitationState.Resolved && resolution.Address is not null)
            return $"<a class=\"citation-link\" href=\"structspec-ref://{resolutionIndex}\">{Escape(label)}</a>";
        // Possible candidates deliberately remain non-clickable: selecting their
        // first item would make a visually uncertain citation behave as a fact.
        if (resolution.State == CitationState.Possible && resolution.Candidates.Count > 0)
            return $"<span class=\"citation-pending\">{Escape(label)}（可能对应，请核对）</span>";
        return $"<span class=\"citation-pending\">{Escape(label)}（待定位）</span>";
    }

    /// <summary>未匹配到解析结果的引用：尽力从原始标记推导可读标签（如
    /// 《混凝土结构设计规范》第 11.3.6 条（待定位）），推导不出才退回通用占位符。</summary>
    private static string PendingElement(string raw)
    {
        var label = BuildRawFallbackLabel(raw);
        return string.IsNullOrEmpty(label)
            ? "<span class=\"citation-pending\">（引用待定位）</span>"
            : $"<span class=\"citation-pending\">{Escape(label)}（待定位）</span>";
    }

    /// <summary>宽松地从原始 [[...]] 标记拆出身份与位置构造展示标签；无法识别时返回 null。
    /// 与解析器不同，这里不拒绝畸形组合位置——未解析引用就是要原样可读地显示出来。</summary>
    private static string? BuildRawFallbackLabel(string raw)
    {
        var inner = raw.Length >= 4 ? raw[2..^2].Trim() : string.Empty;
        var parts = inner.Split('|').Select(part => part.Trim()).Where(part => part.Length > 0).ToList();
        if (parts.Count == 0) return null;
        if (parts[0].Equals("NORM_REF", StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(0);
        if (parts.Count < 2) return null;

        var nameField = parts[0];
        var name = BookName.Match(nameField).Success
            ? BookName.Match(nameField).Groups[1].Value.Trim()
            : nameField.Trim('《', '》');
        var code = ExtractCodeFromText(nameField);
        var clause = parts[1].Trim();
        var sub = parts.Count >= 3 ? parts[2].Trim() : null;
        var granularity = CitationGranularity.ExactClause;
        if (sub is not null)
        {
            if (sub.Equals("整节", StringComparison.Ordinal))
            {
                granularity = CitationGranularity.WholeSection;
                sub = null;
            }
            else if (sub.Contains("条文范围", StringComparison.Ordinal))
            {
                granularity = CitationGranularity.ClauseRange;
                sub = null;
            }
        }
        var reference = new CitationRef(raw, name, code, clause, sub, granularity);
        return BuildCitationLabel(reference, new CitationResolution(reference, CitationState.Pending, null, null, []));
    }

    private static readonly Regex BookName = new(
        @"《([^》]{2,60})》",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RawCodePattern = new(
        @"(?:GB(?:/T)?|GBJ|JGJ(?:/T)?|CECS|DL(?:/T)?|DBJ|JC(?:/T)?|JG(?:/T)?|CJ(?:/T)?|T)\s*\d{1,6}(?:[-－]\d{4})?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string? ExtractCodeFromText(string value)
    {
        var match = RawCodePattern.Match(value);
        return match.Success
            ? string.Concat(match.Value.Where(character => !char.IsWhiteSpace(character))).Replace('－', '-')
            : null;
    }

    /// <summary>先用原文 span（Ref.Raw）精确绑定解析结果，失败则按身份+位置回退匹配。</summary>
    private static (CitationResolution? Resolution, int Index) FindResolution(
        IReadOnlyList<CitationResolution> resolutions,
        string rawSpan)
    {
        for (var i = 0; i < resolutions.Count; i++)
        {
            if (string.Equals(resolutions[i].Ref.Raw, rawSpan, StringComparison.Ordinal))
                return (resolutions[i], i);
        }
        var inner = rawSpan[2..^2];
        var parts = inner.Split('|').Select(part => part.Trim()).Where(part => part.Length > 0).ToList();
        if (parts.Count < 2) return (null, -1);
        for (var i = 0; i < resolutions.Count; i++)
        {
            var r = resolutions[i].Ref;
            var hasName = !string.IsNullOrWhiteSpace(r.StandardName);
            var hasCode = !string.IsNullOrWhiteSpace(r.StandardCode);
            var nameMatch = hasName &&
                parts.Any(p => p.Trim('《', '》').Contains(r.StandardName!, StringComparison.OrdinalIgnoreCase));
            var codeMatch = hasCode &&
                parts.Any(p => p.Replace(" ", string.Empty).Contains(r.StandardCode!, StringComparison.OrdinalIgnoreCase));
            // 只要解析结果带规范身份，就必须由书名或编号真实命中；缺少编号绝不能
            // 被视为“编号匹配成功”，否则同号条文会错误绑定到列表中的另一本规范。
            var identityMatch = hasName || hasCode ? nameMatch || codeMatch : true;
            var clauseMatch = !string.IsNullOrWhiteSpace(r.ClauseNo) &&
                parts.Any(p => string.Equals(NormalizeReferenceLocation(p), NormalizeReferenceLocation(r.ClauseNo), StringComparison.OrdinalIgnoreCase));
            if (identityMatch && clauseMatch) return (resolutions[i], i);
        }
        return (null, -1);
    }

    private static string BuildDocument(string body)
    {
        return $$"""
<!doctype html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline' https://formula.local; script-src 'unsafe-inline' https://formula.local; font-src https://formula.local; img-src 'none'; connect-src 'none'; frame-src 'none'">
<link rel="stylesheet" href="https://formula.local/katex.min.css">
<style>
body{margin:0;padding:14px 16px 22px;font-family:'Microsoft YaHei UI','Microsoft YaHei',sans-serif;font-size:14px;line-height:1.75;color:#162534;background:#F6FAF7}
h1{font-size:19px;margin:16px 0 8px}
h2{font-size:17px;margin:14px 0 6px}
h3{font-size:15px;margin:12px 0 5px}
p{margin:7px 0}
ul,ol{margin:7px 0;padding-left:24px}
li{margin:3px 0}
strong{font-weight:600}
mark{background:#FFF4B2;color:#2F3B47;padding:0 2px;border-radius:2px}
code{font-family:Consolas,'Courier New',monospace;font-size:0.92em;background:#EEF2F6;border:1px solid #E0E6EC;border-radius:3px;padding:0 4px}
hr{border:none;border-top:1px solid #D5DEE7;margin:12px 0}
table{border-collapse:collapse;margin:9px 0;width:100%}
th,td{border:1px solid #C7D3E0;padding:5px 9px;text-align:left;vertical-align:top}
th{background:#EBF3F9;font-weight:600}
tr:nth-child(2n) td{background:#FBFCFE}
a.citation-link{color:#1E90FF;text-decoration:underline;cursor:pointer}
a.citation-link.possible{color:#4682B4}
.citation-pending{color:#8A94A0}
.math-inline{display:inline-block;vertical-align:middle}
.math-block{text-align:center;margin:10px 0;padding:7px 10px;background:#F8FAFD;border-radius:5px;overflow-x:auto}
.katex-fallback{display:inline-block;color:#B00020;background:#FFF4F4;border:1px dashed #E2B6B6;border-radius:4px;padding:2px 8px;white-space:pre-wrap;font-family:Consolas,'Courier New',monospace}
.math-block.katex-fallback{display:block;text-align:left}
</style>
</head>
<body>
<div class="answer">
{{body}}
</div>
<script src="https://formula.local/katex.min.js"></script>
<script>
(function () {
  var nodes = document.querySelectorAll('[data-latex]');
  for (var i = 0; i < nodes.length; i++) {
    (function (el) {
      var latex = el.getAttribute('data-latex');
      try { latex = JSON.parse(latex); } catch (e) { }
      try {
        katex.render(latex, el, {
          throwOnError: false,
          displayMode: el.classList.contains('math-block'),
          strict: 'ignore'
        });
      } catch (e) {
        el.textContent = latex;
        el.classList.add('katex-fallback');
      }
    })(nodes[i]);
  }
})();
</script>
</body>
</html>
""";
    }

    private static string Escape(string text) => WebUtility.HtmlEncode(text);

    private static bool IsTableLine(string line) =>
        line.Trim().StartsWith('|') && line.Count(character => character == '|') >= 2;

    private static bool IsTableDivider(string line) =>
        line.Trim().All(character => character is '|' or '-' or ':' or ' ' or '\t');

    private static bool IsUnorderedListLine(string line) =>
        line.StartsWith("- ", StringComparison.Ordinal) ||
        line.StartsWith("* ", StringComparison.Ordinal) ||
        line.StartsWith("• ", StringComparison.Ordinal);

    private static bool IsOrderedListLine(string line) => OrderedListPattern.IsMatch(line);

    private static string StripOrderedListMarker(string line) => OrderedListPattern.Replace(line, string.Empty);

    private static string NormalizeReferenceLocation(string? value) =>
        (value ?? string.Empty)
            .Replace("．", ".", StringComparison.Ordinal)
            .Replace("第", string.Empty, StringComparison.Ordinal)
            .Replace("条", string.Empty, StringComparison.Ordinal)
            .Trim();

    /// <summary>生成自然、紧凑的引用显示文字：整节/范围显示“共 N 条”命中数，不露出机器标记。</summary>
    private static string BuildCitationLabel(CitationRef reference, CitationResolution resolution)
    {
        var name = !string.IsNullOrWhiteSpace(reference.StandardName)
            ? $"《{reference.StandardName.Trim('《', '》')}》"
            : string.Empty;
        var code = !string.IsNullOrWhiteSpace(reference.StandardCode)
            ? reference.StandardCode
            : string.Empty;
        var standardPart = $"{name}{(!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(code) ? " " : string.Empty)}{code}".Trim();
        var clause = reference.ClauseNo?.Trim() ?? string.Empty;
        string location;
        string? hitSuffix = null;
        switch (reference.Granularity)
        {
            case CitationGranularity.WholeSection:
                location = $"第 {clause} 节";
                if (resolution.Candidates.Count > 0)
                    hitSuffix = $"（共 {resolution.Candidates.Count} 条）";
                break;
            case CitationGranularity.ClauseRange:
                location = $"第 {FormatRange(clause)} 条";
                if (resolution.Candidates.Count > 0)
                    hitSuffix = $"（共 {resolution.Candidates.Count} 条）";
                break;
            default:
                location = string.IsNullOrWhiteSpace(clause)
                    ? "（位置待定位）"
                    : clause.StartsWith("表", StringComparison.Ordinal) || clause.StartsWith("式", StringComparison.Ordinal)
                        ? clause
                        : $"第 {clause} 条";
                break;
        }
        var sub = string.IsNullOrWhiteSpace(reference.SubItem) ? string.Empty : $"第 {reference.SubItem} 款";
        return $"{standardPart} {location}{hitSuffix} {sub}".Trim();
    }

    /// <summary>条文范围显示为自然中文连接号：3.4.2-3.4.6 → 3.4.2～3.4.6。</summary>
    private static string FormatRange(string clause) => clause
        .Replace("-", "～", StringComparison.Ordinal);
}
