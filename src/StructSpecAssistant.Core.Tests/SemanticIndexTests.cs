using StructSpecAssistant.Core;
using Microsoft.Data.Sqlite;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class SemanticIndexTests
{
    [Fact]
    public async Task BuildsIncrementally_AndFindsSemanticallyRelatedEvidence()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecSemanticTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var databasePath = Path.Combine(root, "library.sqlite");
            var database = new LibraryDatabase(databasePath);
            await database.InitializeAsync();
            await database.ReplacePageAsync(
                "建筑结构荷载规范", "测试版", "5", "content/load.html",
                [
                    ("5.1.1", "住宅、宿舍、旅馆、办公楼楼面均布活荷载标准值为 2.0 kN/m²。", "c-5-1-1", false),
                    ("5.1.2", "教室、食堂、餐厅楼面均布活荷载标准值为 2.5 kN/m²。", "c-5-1-2", false)
                ], sourceRole: SourceRole.Normative);
            await database.ReplacePageAsync(
                "混凝土结构设计规范", "测试版", "8", "content/beam.html",
                [("8.5.1", "钢筋混凝土梁纵向受拉钢筋的最小配筋率应符合本条规定。", "c-8-5-1", false)], sourceRole: SourceRole.Normative);
            await database.UpsertVerifiedTableAsync(
                "建筑结构荷载规范", "测试版",
                new("民用建筑楼面均布活荷载", "content/load.html", "table-5-1-1",
                    "| 类别 | 标准值 kN/m² |\n|---|---:|\n| 住宅、宿舍 | 2.0 |\n| 教室、食堂 | 2.5 |",
                    "住宅、宿舍 2.0；教室、食堂 2.5"));

            var model = SemanticModelLocator.Find();
            Assert.False(string.IsNullOrWhiteSpace(model));
            var first = await new SemanticIndexBuilder(databasePath, model!).BuildAsync();
            Assert.True(first.Embedded >= 4);
            Assert.True(await SemanticIndexBuilder.IsReadyAsync(databasePath));

            var second = await new SemanticIndexBuilder(databasePath, model!).BuildAsync();
            Assert.Equal(0, second.Embedded);
            Assert.Equal(first.Total, second.Reused);

            var results = await database.SearchForQuestionAsync("住宅房间楼板每平方米应取多大的使用荷载", 10);
            Assert.NotEmpty(results);
            Assert.Contains(results.Take(3), result =>
                result.Body.Contains("2.0", StringComparison.Ordinal) &&
                result.DocumentName.Contains("荷载", StringComparison.Ordinal));
            Assert.All(results.Take(3), result => Assert.False(string.IsNullOrWhiteSpace(result.SourcePath)));
            var exact = await database.SearchForQuestionAsync("请解释 5.1.1 条的规定", 10);
            Assert.Equal("5.1.1", exact[0].ClauseNo);
            Assert.Contains("精确条文号", exact[0].MatchReason, StringComparison.Ordinal);
            var hybrid = await new SemanticIndexSearcher(databasePath, model!)
                .SearchAsync("住宅、宿舍楼面均布活荷载", 10);
            Assert.Contains(hybrid, result =>
                result.MatchReason.Contains("FTS5", StringComparison.Ordinal) &&
                result.MatchReason.Contains("语义相似", StringComparison.Ordinal));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData("5.1.1 条规定是什么", 6, "精确条文")]
    [InlineData("住宅楼面活荷载是多少", 8, "直接数值")]
    [InlineData("梁有哪些构造要求，请全部列出", 40, "综合问题")]
    [InlineData("梁端锚固怎么处理", 20, "普通问题")]
    public void EvidenceBudget_IsDynamic(string question, int expected, string scope)
    {
        var selection = EvidenceBudgetPlanner.Select(question, []);
        Assert.Equal(expected, selection.RequestedCount);
        Assert.Equal(scope, selection.Scope);
    }
}
