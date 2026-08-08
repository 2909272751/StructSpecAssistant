using Microsoft.Data.Sqlite;
using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

/// <summary>
/// SourceRole 来源角色与精确引用改造的聚焦回归测试：
/// 同条号/同锚点正文与说明消歧、默认搜索排除非正文角色、显式开关、
/// schema migration 幂等、精确候选查询不截断、dry-run 不修改数据库。
/// </summary>
public sealed class SourceRoleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.SourceRoleTests", Guid.NewGuid().ToString("N"));

    private async Task<LibraryDatabase> CreateLibraryAsync()
    {
        Directory.CreateDirectory(_root);
        var database = new LibraryDatabase(Path.Combine(_root, "library.sqlite"));
        await database.InitializeAsync();
        return database;
    }

    private async Task<LibraryDatabase> CreateBodyAndExplanationLibraryAsync()
    {
        var database = await CreateLibraryAsync();
        // 同一规范、同一规范编号、同一条号 8.4.2、同一锚点 clause-8-4-2：
        // 正文页与 [附条文说明] 页并存（SPEC 已确认的真实缺陷场景）。
        await database.ReplacePageAsync(
            "混凝土结构设计规范", "GB50010-2010", "8", "content/混凝土结构设计规范/8.html",
            [("8.4.2", "正文：受拉钢筋的锚固长度应符合本条规定。", "clause-8-4-2", false)], sourceRole: SourceRole.Normative);
        await database.ReplacePageAsync(
            "混凝土结构设计规范[附条文说明]", "GB50010-2010", "8", "content/混凝土结构设计规范/8-说明.html",
            [("8.4.2", "条文说明：本条为强制性条文，应严格执行。", "clause-8-4-2", false)], sourceRole: SourceRole.Explanation);
        return database;
    }

    [Fact]
    public async Task SchemaMigration_IsIdempotent_AndAddsSourceRoleWithDefaultUnknown()
    {
        var database = await CreateLibraryAsync();
        await database.InitializeAsync(); // 重复运行必须安全
        await database.InitializeAsync();
        await database.ReplacePageAsync(
            "混凝土结构设计规范", "GB50010-2010", "8", "content/混凝土结构设计规范/8.html",
            [("8.4.2", "正文。", "clause-8-4-2", false)]);
        await database.UpsertPageAsync(
            "混凝土结构设计规范", "GB50010-2010", "封面", "封面文字。",
            "content/混凝土结构设计规范/cover.html", PageKind.DocumentFrontMatter, "封面。");

        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_root, "library.sqlite")}");
        await connection.OpenAsync();
        var clausesCols = connection.CreateCommand();
        clausesCols.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Clauses') WHERE name='SourceRole'";
        Assert.Equal(1L, (long)(await clausesCols.ExecuteScalarAsync())!);
        var pagesCols = connection.CreateCommand();
        pagesCols.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Pages') WHERE name='SourceRole'";
        Assert.Equal(1L, (long)(await pagesCols.ExecuteScalarAsync())!);
        var clausesIndex = connection.CreateCommand();
        clausesIndex.CommandText = "SELECT COUNT(*) FROM pragma_index_list('Clauses') WHERE name='IX_Clauses_Role'";
        Assert.Equal(1L, (long)(await clausesIndex.ExecuteScalarAsync())!);
        var pagesIndex = connection.CreateCommand();
        pagesIndex.CommandText = "SELECT COUNT(*) FROM pragma_index_list('Pages') WHERE name='IX_Pages_Role'";
        Assert.Equal(1L, (long)(await pagesIndex.ExecuteScalarAsync())!);
        // 未显式指定角色时默认 'Unknown'（不得冒充正文）。
        var defaultRole = connection.CreateCommand();
        defaultRole.CommandText = "SELECT SourceRole FROM Clauses LIMIT 1";
        Assert.Equal("Unknown", (string)(await defaultRole.ExecuteScalarAsync())!);
        var defaultPageRole = connection.CreateCommand();
        defaultPageRole.CommandText = "SELECT SourceRole FROM Pages LIMIT 1";
        Assert.Equal("Unknown", (string)(await defaultPageRole.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task DefaultSearch_ExcludesExplanationRevisionDraftHistoricalAndUnknown()
    {
        var database = await CreateLibraryAsync();
        await database.ReplacePageAsync(
            "混凝土结构设计规范", "GB50010-2010", "8", "content/混凝土结构设计规范/8.html",
            [("8.4.2", "正文：受拉钢筋的锚固长度应符合本条规定。", "clause-8-4-2", false)], sourceRole: SourceRole.Normative);
        await database.ReplacePageAsync(
            "混凝土结构设计规范[附条文说明]", "GB50010-2010", "8", "content/混凝土结构设计规范/8-说明.html",
            [("8.4.2", "条文说明：本条为强制性条文。", "clause-8-4-2-e", false)], sourceRole: SourceRole.Explanation);
        await database.ReplacePageAsync(
            "混凝土结构设计规范(修订说明)", "GB50010-2010", "8", "content/混凝土结构设计规范修订说明/rev.html",
            [("8.4.2", "修订说明：本条局部修订。", "clause-8-4-2-r", false)], sourceRole: SourceRole.Revision);
        await database.ReplacePageAsync(
            "混凝土结构设计规范(征求意见稿)", "GB50010-2010", "8", "content/混凝土结构设计规范征求意见/draft.html",
            [("8.4.2", "征求意见稿条文。", "clause-8-4-2-d", false)], sourceRole: SourceRole.Draft);
        await database.ReplacePageAsync(
            "混凝土结构设计规范(历史版)", "GB50010-2010", "8", "content/混凝土结构设计规范历史/old.html",
            [("8.4.2", "已废止旧版条文。", "clause-8-4-2-h", false)], sourceRole: SourceRole.Historical);
        await database.ReplacePageAsync(
            "旧库未分类规范", "GB50010-2010", "8", "content/旧库未分类规范/other.html",
            [("8.4.2", "未分类记录，不得冒充正文。", "clause-8-4-2-u", false)]);

        var results = await database.SearchAsync("8.4.2");
        var single = Assert.Single(results);
        Assert.Equal("content/混凝土结构设计规范/8.html", single.SourcePath);
        Assert.Equal(SourceRole.Normative, single.SourceRole);
        Assert.Equal("clause-8-4-2", single.Anchor);
    }

    [Fact]
    public async Task Search_WithExplanationSwitch_IncludesExplanationButNotRevisionOrUnknown()
    {
        var database = await CreateLibraryAsync();
        await database.ReplacePageAsync(
            "混凝土结构设计规范", "GB50010-2010", "8", "content/混凝土结构设计规范/8.html",
            [("8.4.2", "正文。", "clause-8-4-2", false)], sourceRole: SourceRole.Normative);
        await database.ReplacePageAsync(
            "混凝土结构设计规范[附条文说明]", "GB50010-2010", "8", "content/混凝土结构设计规范/8-说明.html",
            [("8.4.2", "条文说明。", "clause-8-4-2-e", false)], sourceRole: SourceRole.Explanation);
        await database.ReplacePageAsync(
            "混凝土结构设计规范(修订说明)", "GB50010-2010", "8", "content/混凝土结构设计规范修订说明/rev.html",
            [("8.4.2", "修订说明。", "clause-8-4-2-r", false)], sourceRole: SourceRole.Revision);
        await database.ReplacePageAsync(
            "旧库未分类规范", "GB50010-2010", "8", "content/旧库未分类规范/other.html",
            [("8.4.2", "未分类。", "clause-8-4-2-u", false)]);

        var results = await database.SearchAsync(
            "8.4.2", 30, null, default, new SourceRoleFilter(IncludeExplanation: true));
        Assert.Contains(results, result => result.SourceRole == SourceRole.Normative);
        Assert.Contains(results, result => result.SourceRole == SourceRole.Explanation);
        Assert.DoesNotContain(results, result => result.SourceRole == SourceRole.Revision);
        Assert.DoesNotContain(results, result => result.SourceRole == SourceRole.Unknown);
    }

    [Fact]
    public async Task Search_WithRevisionHistorySwitch_IncludesRevisionAndHistorical()
    {
        var database = await CreateLibraryAsync();
        await database.ReplacePageAsync(
            "混凝土结构设计规范", "GB50010-2010", "8", "content/混凝土结构设计规范/8.html",
            [("8.4.2", "正文。", "clause-8-4-2", false)], sourceRole: SourceRole.Normative);
        await database.ReplacePageAsync(
            "混凝土结构设计规范(修订说明)", "GB50010-2010", "8", "content/混凝土结构设计规范修订说明/rev.html",
            [("8.4.2", "修订说明。", "clause-8-4-2-r", false)], sourceRole: SourceRole.Revision);
        await database.ReplacePageAsync(
            "混凝土结构设计规范(征求意见稿)", "GB50010-2010", "8", "content/混凝土结构设计规范征求意见/draft.html",
            [("8.4.2", "征求意见稿。", "clause-8-4-2-d", false)], sourceRole: SourceRole.Draft);
        await database.ReplacePageAsync(
            "混凝土结构设计规范(历史版)", "GB50010-2010", "8", "content/混凝土结构设计规范历史/old.html",
            [("8.4.2", "历史版。", "clause-8-4-2-h", false)], sourceRole: SourceRole.Historical);
        await database.ReplacePageAsync(
            "混凝土结构设计规范[附条文说明]", "GB50010-2010", "8", "content/混凝土结构设计规范/8-说明.html",
            [("8.4.2", "条文说明。", "clause-8-4-2-e", false)], sourceRole: SourceRole.Explanation);

        var results = await database.SearchAsync(
            "8.4.2", 30, null, default, new SourceRoleFilter(IncludeRevisionHistory: true));
        Assert.Contains(results, result => result.SourceRole == SourceRole.Normative);
        Assert.Contains(results, result => result.SourceRole == SourceRole.Revision);
        Assert.Contains(results, result => result.SourceRole == SourceRole.Draft);
        Assert.Contains(results, result => result.SourceRole == SourceRole.Historical);
        Assert.DoesNotContain(results, result => result.SourceRole == SourceRole.Explanation); // 独立开关未开
        Assert.DoesNotContain(results, result => result.SourceRole == SourceRole.Unknown);
    }

    [Fact]
    public async Task PlainCitation_ResolvesNormativeBody_WhenExplanationSharesClauseAndAnchor()
    {
        var database = await CreateBodyAndExplanationLibraryAsync();
        var resolver = new CitationResolver(database);
        // 普通引用（未带“条文说明”）：正文与说明同条号同锚点时只解析正文精确 SourcePath。
        var refs = CitationProtocolParser.ParseDistinct(
            "按[[NORM_REF|混凝土结构设计规范|8.4.2|第1款]]执行。");
        var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

        var result = await resolver.ResolveAsync(refs, selected);
        var resolution = Assert.Single(result);

        Assert.Equal(CitationState.Resolved, resolution.State);
        Assert.Equal("content/混凝土结构设计规范/8.html", resolution.SourcePath);
        Assert.Equal("clause-8-4-2", resolution.Anchor);
        Assert.Equal("clause-8-4-2", resolution.Candidates[0].Anchor);
    }

    [Fact]
    public async Task ExplicitExplanationCitation_ResolvesExplanationSourcePath()
    {
        var database = await CreateBodyAndExplanationLibraryAsync();
        var resolver = new CitationResolver(database);
        // 引用明确包含“条文说明/附条文说明”时允许并优先 Explanation。
        var refs = CitationProtocolParser.ParseDistinct(
            "按[[NORM_REF|混凝土结构设计规范|8.4.2|附条文说明 第1款]]执行。");
        var selected = new HashSet<string>(["混凝土结构设计规范"], StringComparer.Ordinal);

        var result = await resolver.ResolveAsync(refs, selected);
        var resolution = Assert.Single(result);

        Assert.Equal(CitationState.Resolved, resolution.State);
        Assert.Equal("content/混凝土结构设计规范/8-说明.html", resolution.SourcePath);
        Assert.Equal("clause-8-4-2", resolution.Anchor);
        Assert.Equal("clause-8-4-2", resolution.Candidates[0].Anchor);
    }

    [Fact]
    public async Task GetClauseCandidates_ReturnsAllCandidatesWithoutTopNTruncation()
    {
        var database = await CreateLibraryAsync();
        // 同一规范/条号插入多条候选（超过任何全文 Top-N 数量），必须全部返回。
        for (var index = 0; index < 6; index++)
        {
            await database.ReplacePageAsync(
                "混凝土结构设计规范", "GB50010-2010", "8", $"content/混凝土结构设计规范/{8 + index}.html",
                [("8.4.2", $"正文候选 {index}。", "clause-8-4-2", false)], sourceRole: SourceRole.Normative);
        }
        await database.ReplacePageAsync(
            "混凝土结构设计规范[附条文说明]", "GB50010-2010", "8", "content/混凝土结构设计规范/8-说明.html",
            [("8.4.2", "条文说明。", "clause-8-4-2-e", false)], sourceRole: SourceRole.Explanation);

        var candidates = await database.GetClauseCandidatesAsync(
            "8.4.2", null, new SourceRoleFilter(IncludeExplanation: true));
        Assert.Equal(7, candidates.Count);
        Assert.All(candidates, result => Assert.Equal("8.4.2", result.ClauseNo));

        // 默认只返回 Normative。
        var normativeOnly = await database.GetClauseCandidatesAsync("8.4.2", null);
        Assert.Equal(6, normativeOnly.Count);
        Assert.All(normativeOnly, result => Assert.Equal(SourceRole.Normative, result.SourceRole));
    }

    [Fact]
    public async Task DryRunBackfill_DoesNotModifyDatabase_AndRealBackfillIsIdempotent()
    {
        var database = await CreateLibraryAsync();
        await database.ReplacePageAsync(
            "混凝土结构设计规范", "GB50010-2010", "8", "content/混凝土结构设计规范/8.html",
            [("8.4.2", "正文：受拉钢筋的锚固长度应符合本条规定。", "clause-8-4-2", false)]);
        await database.UpsertPageAsync(
            "混凝土结构设计规范[附条文说明]", "GB50010-2010", "条文说明", "条文说明",
            "content/混凝土结构设计规范/84646_200.html", PageKind.DocumentFrontMatter, "说明根页");
        await database.ReplacePageAsync(
            "混凝土结构设计规范[附条文说明]", "GB50010-2010", "8", "content/混凝土结构设计规范/84646_200_201.html",
            [("8.4.2", "条文说明：本条为强制性条文，应严格执行。", "clause-8-4-2-e", false)]);
        await database.UpsertPageAsync(
            "混凝土结构设计规范", "GB50010-2010", "术语与符号", "本规范术语、符号与编制说明。",
            "content/混凝土结构设计规范/terms.html", PageKind.SupplementaryContent, "术语页。");

        var before = await CountNonUnknownAsync();
        Assert.Equal(0, before);
        var dry = await new SourceRoleBackfiller().BackfillAsync(_root, dryRun: true);
        Assert.True(dry.DryRun);
        Assert.Equal(2, dry.ClausesProcessed);
        Assert.Equal(1, dry.PagesProcessed);
        Assert.Equal(1, dry.ByRole[SourceRoles.ToDbValue(SourceRole.Normative)]);
        Assert.Equal(2, dry.ByRole[SourceRoles.ToDbValue(SourceRole.Explanation)]);
        Assert.Equal(1, dry.UnknownRemaining); // 术语页无可靠标记，保留 Unknown
        Assert.Equal(0, await CountNonUnknownAsync()); // dry-run 不写库

        var real = await new SourceRoleBackfiller().BackfillAsync(_root, dryRun: false);
        Assert.False(real.DryRun);
        Assert.Equal(2, real.ClausesProcessed);
        Assert.Equal(3, await CountNonUnknownAsync());

        // 幂等：再次 dry-run 无新候选。
        var again = await new SourceRoleBackfiller().BackfillAsync(_root, dryRun: true);
        Assert.Equal(0, again.ClausesProcessed);
        Assert.Equal(0, again.PagesProcessed);
    }

    [Fact]
    public async Task Backfill_ExplanationTree_ClassifiesChildWithoutRepeatedMarker()
    {
        var database = await CreateLibraryAsync();
        await database.UpsertPageAsync(
            "混凝土结构设计规范[附条文说明]", "GB50010-2010", "条文说明", "条文说明",
            "content/spec/84646_2438480.html", PageKind.DocumentFrontMatter, "说明根页");
        await database.ReplacePageAsync(
            "混凝土结构设计规范[附条文说明]", "GB50010-2010", "8",
            "content/spec/84646_2438480_2438515_2438519.html",
            [("8.4.2", "由于近年来钢筋强度提高，对应用范围及直径限制适当加严。", "clause-8-4-2", false)]);

        var report = await new SourceRoleBackfiller().BackfillAsync(_root, dryRun: false);
        Assert.True(report.ByRole["Explanation"] >= 2);

        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_root, "library.sqlite")}");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT SourceRole FROM Clauses WHERE Anchor='clause-8-4-2'";
        Assert.Equal("Explanation", (string)(await command.ExecuteScalarAsync())!);
    }

    private async Task<long> CountNonUnknownAsync()
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_root, "library.sqlite")}");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT COUNT(*) FROM Clauses WHERE SourceRole<>'Unknown')
                 + (SELECT COUNT(*) FROM Pages WHERE SourceRole<>'Unknown');
            """;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        // WAL/连接池释放可能滞后，保持清理确定性，避免并行套件下误报失败。
        for (var attempt = 0; attempt < 12 && Directory.Exists(_root); attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException) when (attempt < 11)
            {
                SqliteConnection.ClearAllPools();
                Thread.Sleep(80);
            }
        }
    }
}
