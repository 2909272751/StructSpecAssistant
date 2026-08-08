using System.Data;

namespace StructSpecAssistant.Core;

public static class MarkdownTableParser
{
    public static DataView Parse(string markdown)
    {
        var rows = markdown.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()).Where(line => line.StartsWith('|')).ToList();
        var table = new DataTable();
        if (rows.Count == 0) return table.DefaultView;
        var header = Cells(rows[0]);
        for (var index = 0; index < header.Count; index++)
            table.Columns.Add(string.IsNullOrWhiteSpace(header[index]) ? $"列 {index + 1}" : header[index]);
        foreach (var line in rows.Skip(1))
        {
            var cells = Cells(line);
            if (cells.All(cell => cell.All(character => character is '-' or ':' or ' '))) continue;
            var row = table.NewRow();
            for (var index = 0; index < Math.Min(cells.Count, table.Columns.Count); index++) row[index] = cells[index];
            table.Rows.Add(row);
        }
        return table.DefaultView;
    }

    private static List<string> Cells(string line) => line.Trim().Trim('|').Split('|').Select(cell => cell.Trim()).ToList();
}
