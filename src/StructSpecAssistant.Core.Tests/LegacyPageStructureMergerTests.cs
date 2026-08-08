using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class LegacyPageStructureMergerTests
{
    [Fact]
    public void PreservesExistingClausesAndAppendsMissingVisualEvidence()
    {
        const string current = """
            <html><body><p id="clause-6-2-1">6.2.1 原有条文</p></body></html>
            """;
        const string decoded = """
            <html><body>
            <p>Table 5.1.1 Loads</p>
            <table><tr><th>项目</th><th>数值</th></tr><tr><td>住宅</td><td>2.0</td></tr></table>
            <img src="images/formula-1.png">
            </body></html>
            """;

        var merged = LegacyPageStructureMerger.Merge(current, decoded, out var tables, out var images);

        Assert.Equal(1, tables);
        Assert.Equal(1, images);
        Assert.Contains("clause-6-2-1", merged, StringComparison.Ordinal);
        Assert.Contains("<table", merged, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<caption>Table 5.1.1 Loads</caption>", merged, StringComparison.Ordinal);
        Assert.Contains("images/formula-1.png", merged, StringComparison.Ordinal);
        Assert.Contains("charset=\"utf-8\"", merged, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DoesNotDuplicateExistingStructure()
    {
        const string html = """
            <html><body>
            <table><tr><td>同一表格</td></tr></table>
            <img src="images/formula-1.png">
            </body></html>
            """;

        var merged = LegacyPageStructureMerger.Merge(html, html, out var tables, out var images);

        Assert.Equal(0, tables);
        Assert.Equal(0, images);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(merged, "<table"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(merged, "<img"));
    }
}
