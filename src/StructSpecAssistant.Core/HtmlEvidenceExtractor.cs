using HtmlAgilityPack;
using System.Text;
using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

public static partial class HtmlEvidenceExtractor
{
    public static (string Html, IReadOnlyList<TableRecord> Tables, IReadOnlyList<FigureRecord> Figures) Extract(string html, string sourcePath)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var tables = new List<TableRecord>();
        var tableNodes = document.DocumentNode.Descendants("table").ToList();
        for (var index = 0; index < tableNodes.Count; index++)
        {
            var table = tableNodes[index];
            var anchor = $"table-{index + 1}";
            table.SetAttributeValue("id", anchor);
            var title = GetTableTitle(table, index + 1);
            var grid = ExpandTable(table);
            if (grid.Count == 0) continue;
            var markdown = ToMarkdown(title, grid);
            tables.Add(new TableRecord(title, sourcePath, anchor, markdown, ToPlainText(title, grid)));
        }

        var figures = new List<FigureRecord>();
        string? latestClause = null;
        var figureIndex = 0;
        foreach (var node in document.DocumentNode.Descendants())
        {
            var id = node.GetAttributeValue("id", string.Empty);
            if (id.StartsWith("clause-", StringComparison.Ordinal)) latestClause = id;
            if (!node.Name.Equals("img", StringComparison.OrdinalIgnoreCase)) continue;
            var src = node.GetAttributeValue("src", string.Empty);
            if (string.IsNullOrWhiteSpace(src)) continue;
            figureIndex++;
            var anchor = $"figure-{figureIndex}";
            node.SetAttributeValue("id", anchor);
            var caption = GetFigureCaption(node);
            figures.Add(new FigureRecord(ClassifyFigure(src, caption), caption, sourcePath, anchor, src, latestClause));
        }
        return (HtmlDocumentEncoding.EnsureUtf8Meta(document.DocumentNode.OuterHtml), tables, figures);
    }

    private static List<List<string>> ExpandTable(HtmlNode table)
    {
        var rows = new List<List<string>>();
        var carry = new Dictionary<int, (string Value, int Remaining)>();
        foreach (var tr in table.Descendants("tr"))
        {
            var row = new List<string>();
            var multilineCells = new Dictionary<int, IReadOnlyList<string>>();
            foreach (var pair in carry.ToArray())
            {
                EnsureColumn(row, pair.Key);
                row[pair.Key] = pair.Value.Value;
                if (pair.Value.Remaining == 1) carry.Remove(pair.Key);
                else carry[pair.Key] = (pair.Value.Value, pair.Value.Remaining - 1);
            }
            var column = 0;
            foreach (var cell in tr.ChildNodes.Where(node => node.Name is "td" or "th"))
            {
                while (column < row.Count && !string.IsNullOrEmpty(row[column])) column++;
                var lines = ExtractCellLines(cell);
                var value = string.Join(" ", lines);
                var colspan = ParseSpan(cell.GetAttributeValue("colspan", "1"));
                var rowspan = ParseSpan(cell.GetAttributeValue("rowspan", "1"));
                for (var offset = 0; offset < colspan; offset++)
                {
                    var target = column + offset;
                    EnsureColumn(row, target);
                    row[target] = value;
                    multilineCells[target] = lines;
                    if (rowspan > 1) carry[target] = (value, rowspan - 1);
                }
                column += colspan;
            }
            var lineCount = multilineCells.Values.Select(lines => lines.Count).DefaultIfEmpty(1).Max();
            var alignedMultilineCells = multilineCells.Values.Count(lines => lines.Count == lineCount);
            if (lineCount > 1 && alignedMultilineCells >= 2)
            {
                for (var lineIndex = 0; lineIndex < lineCount; lineIndex++)
                {
                    var expanded = row.ToList();
                    foreach (var pair in multilineCells)
                        expanded[pair.Key] = pair.Value.Count == lineCount
                            ? pair.Value[lineIndex]
                            : string.Join(" ", pair.Value);
                    if (expanded.Any(value => !string.IsNullOrWhiteSpace(value))) rows.Add(expanded);
                }
            }
            else if (row.Any(value => !string.IsNullOrWhiteSpace(value))) rows.Add(row);
        }
        var width = rows.Count == 0 ? 0 : rows.Max(row => row.Count);
        foreach (var row in rows) while (row.Count < width) row.Add(string.Empty);
        return rows;
    }

    private static IReadOnlyList<string> ExtractCellLines(HtmlNode cell)
    {
        var htmlWithBreaks = System.Text.RegularExpressions.Regex.Replace(
            cell.InnerHtml,
            @"<br\s*/?>",
            "\n",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase |
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        var fragment = new HtmlDocument();
        fragment.LoadHtml(htmlWithBreaks);
        var lines = HtmlEntity.DeEntitize(fragment.DocumentNode.InnerText)
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();
        return lines.Count == 0 ? [string.Empty] : lines;
    }

    private static string GetTableTitle(HtmlNode table, int index)
    {
        var caption = Normalize(table.SelectSingleNode(".//caption")?.InnerText ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(caption)) return caption;
        var previous = table.PreviousSibling;
        while (previous is not null)
        {
            var text = Normalize(previous.InnerText);
            if (!string.IsNullOrWhiteSpace(text)) return text.Length > 120 ? text[..120] : text;
            previous = previous.PreviousSibling;
        }
        var precedingParagraph = table.SelectSingleNode("preceding::p[normalize-space()][1]");
        var precedingText = Normalize(precedingParagraph?.InnerText ?? string.Empty);
        if (!string.IsNullOrWhiteSpace(precedingText))
            return precedingText.Length > 120 ? precedingText[..120] : precedingText;
        return $"表 {index}";
    }

    private static string GetFigureCaption(HtmlNode image)
    {
        var alt = Normalize(image.GetAttributeValue("alt", string.Empty));
        if (!string.IsNullOrWhiteSpace(alt)) return alt;
        var title = Normalize(image.GetAttributeValue("title", string.Empty));
        if (!string.IsNullOrWhiteSpace(title)) return title;
        // Never use the whole body/large container as an image caption. A page may mention
        // "表3.2.1" hundreds of characters earlier; that made line drawings look like tables.
        var parent = image.ParentNode;
        var nearby = Normalize(parent?.InnerText ?? string.Empty);
        if (parent is not null && parent.Name is not "body" and not "html" && nearby.Length is > 0 and <= 160)
            return nearby;

        // CHM pages commonly put a caption/"表 x.x.x" in the preceding block and
        // the image alone in the next block. Preserve that local context so image
        // tables can be compiled without relying on their opaque file names.
        var cursor = image.ParentNode?.PreviousSibling ?? image.PreviousSibling;
        for (var index = 0; cursor is not null && index < 4; index++, cursor = cursor.PreviousSibling)
        {
            var text = Normalize(cursor.InnerText);
            if (!string.IsNullOrWhiteSpace(text)) return text.Length > 160 ? text[..160] : text;
        }
        return string.Empty;
    }

    private static FigureKind ClassifyFigure(string source, string caption)
    {
        var signal = $"{source} {caption}";
        if (FormulaRegex().IsMatch(signal)) return FigureKind.Formula;
        if (DiagramRegex().IsMatch(signal)) return FigureKind.Diagram;
        if (TableImageRegex().IsMatch(signal)) return FigureKind.TableImage;
        // In this CHM, small GIF line drawings are predominantly construction/detail diagrams.
        // Explicit formula/table signals above always take precedence.
        if (source.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return FigureKind.Diagram;
        return FigureKind.GenericImage;
    }

    private static string ToMarkdown(string title, IReadOnlyList<List<string>> rows)
    {
        var builder = new StringBuilder($"表：{title}\n");
        var header = rows[0].ToList();
        var dataStart = 1;
        if (rows.Count >= 2 &&
            header.Count == rows[1].Count &&
            string.Equals(header[0], rows[1][0], StringComparison.Ordinal) &&
            header.Skip(1).Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal).Count() == 1)
        {
            for (var column = 1; column < header.Count; column++)
                if (!string.IsNullOrWhiteSpace(rows[1][column]))
                    header[column] = rows[1][column];
            dataStart = 2;
        }
        builder.Append("| ").Append(string.Join(" | ", header.Select(EscapeCell))).AppendLine(" |");
        builder.Append("| ").Append(string.Join(" | ", header.Select(_ => "---"))).AppendLine(" |");
        foreach (var row in rows.Skip(dataStart)) builder.Append("| ").Append(string.Join(" | ", row.Select(EscapeCell))).AppendLine(" |");
        return builder.ToString().TrimEnd();
    }

    private static string ToPlainText(string title, IReadOnlyList<List<string>> rows) => $"表 {title} {string.Join(" ", rows.SelectMany(row => row))}";
    private static string EscapeCell(string value) => value.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");
    private static string Normalize(string value) => WhitespaceRegex().Replace(HtmlEntity.DeEntitize(value), " ").Trim();
    private static int ParseSpan(string value) => int.TryParse(value, out var result) ? Math.Clamp(result, 1, 64) : 1;
    private static void EnsureColumn(List<string> row, int column) { while (row.Count <= column) row.Add(string.Empty); }

    [GeneratedRegex("\\s+", RegexOptions.CultureInvariant)] private static partial Regex WhitespaceRegex();
    [GeneratedRegex("公式|equation|formula", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex FormulaRegex();
    [GeneratedRegex("\\u8868\\s*\\d|\\u8868\\s*[一二三四五六七八九十]+|\\u8868\\u683c|table", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex TableImageRegex();
    [GeneratedRegex("图|diagram|detail|示意", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex DiagramRegex();
}
