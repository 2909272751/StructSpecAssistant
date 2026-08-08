using Microsoft.Data.Sqlite;
using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class CitationRepairServiceTests
{
    private static async Task<LibraryDatabase> CreateLibraryAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.CitationRepairServiceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
        await database.InitializeAsync();
        // 歧义后缀基础子句 6.2.13（措辞与语义上下文无关，确定性反查靠条号）。
        await database.ReplacePageAsync(
            "建筑抗震设计规范", "GB50011-2010", "6", "content/建筑抗震设计规范/6.html",
            [("6.2.13", "受压区高度与相对界限受压区高度的关系应符合规定。", "c6213", false)], sourceRole: SourceRole.Normative);
        // 缺失父章节 11.7 的严格子子句。
        await database.ReplacePageAsync(
            "建筑抗震设计规范", "GB50011-2010", "11", "content/建筑抗震设计规范/11.html",
            [("11.7.1", "剪力墙构造边缘构件的设置应符合规定。", "c1171", false), ("11.7.2", "剪力墙约束边缘构件的设置应符合规定。", "c1172", false)],
            sourceRole: SourceRole.Normative);
        // 供语义/声明上下文命中的条文。
        await database.ReplacePageAsync(
            "建筑抗震设计规范", "GB50011-2010", "8", "content/建筑抗震设计规范/8.html",
            [("8.3.1", "框架梁梁端底面和顶面纵向受力钢筋配筋率应符合规定。", "c831", false)],
            sourceRole: SourceRole.Normative);
        // 另一本已勾选但条号不同的规范，用于验证所选标准过滤。
        await database.ReplacePageAsync(
            "建筑结构荷载规范", "GB50009-2012", "5", "content/建筑结构荷载规范/5.html",
            [("5.1.1", "楼面活荷载标准值按表采用。", "c511", false)], sourceRole: SourceRole.Normative);
        return database;
    }

    private static HashSet<string> Selected(params string[] names) => new(names, StringComparer.Ordinal);

    private static async Task<CitationResolution> ResolveThenRepairAsync(
        LibraryDatabase database, string text, IReadOnlySet<string> selected, string sourceText)
    {
        var resolver = new CitationResolver(database);
        var refs = CitationProtocolParser.ParseDistinct(text);
        var parsed = await resolver.ResolveAsync(refs, selected);
        var repair = new CitationRepairService(database);
        var repaired = await repair.RepairAsync(parsed, sourceText, selected);
        return Assert.Single(repaired);
    }

    [Fact]
    public async Task AmbiguousSuffixRepairsToBaseClausePossible()
    {
        var database = await CreateLibraryAsync();
        try
        {
            var selected = Selected("建筑抗震设计规范");
            var text = "按[[NORM_REF|建筑抗震设计规范|6.2.13-2]]执行。";
            var resolution = await ResolveThenRepairAsync(database, text, selected, text);

            // 精确阶段因整号 6.2.13-2 未命中而待核实；反查剥离出基础子句 6.2.13。
            Assert.Equal(CitationState.Possible, resolution.State);
            Assert.Null(resolution.SourcePath); // 不伪造精确导航入口
            var candidate = Assert.Single(resolution.Candidates);
            Assert.Equal("6.2.13", candidate.ClauseNo);
            Assert.Equal("c6213", candidate.Anchor);
            Assert.Equal("content/建筑抗震设计规范/6.html", candidate.SourcePath); // 真实可点击目标
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task MissingParentSectionRepairsToStrictChildCandidates()
    {
        var database = await CreateLibraryAsync();
        try
        {
            var selected = Selected("建筑抗震设计规范");
            var text = "按[[NORM_REF|建筑抗震设计规范|11.7]]执行。";
            var resolution = await ResolveThenRepairAsync(database, text, selected, text);

            Assert.Equal(CitationState.Possible, resolution.State);
            Assert.Equal(["11.7.1", "11.7.2"], resolution.Candidates.Select(item => item.ClauseNo).ToList());
            Assert.All(resolution.Candidates, item =>
            {
                Assert.NotNull(item.SourcePath);
                Assert.NotNull(item.Anchor);
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task ClaimContextSemanticLookupProducesPossibleCandidate()
    {
        var database = await CreateLibraryAsync();
        try
        {
            var selected = Selected("建筑抗震设计规范");
            var text = "按[[NORM_REF|建筑抗震设计规范|9.9.9|1]]，梁端纵向受力钢筋的配筋率应满足规定。";
            var resolution = await ResolveThenRepairAsync(database, text, selected, text);

            // 整号 9.9.9 不存在且非父章节；用“条号 + 附近声明文本”反查到 8.3.1。
            Assert.Equal(CitationState.Possible, resolution.State);
            var candidate = Assert.Single(resolution.Candidates);
            Assert.Equal("8.3.1", candidate.ClauseNo);
            Assert.Equal("content/建筑抗震设计规范/8.html", candidate.SourcePath);
            Assert.Equal("c831", candidate.Anchor);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task RepairRestrictsCandidatesToSelectedStandards()
    {
        var database = await CreateLibraryAsync();
        try
        {
            // 只勾选“建筑结构荷载规范”，引用“建筑抗震设计规范”的 9.9.9：反查不得越范围产出候选。
            var selected = Selected("建筑结构荷载规范");
            var text = "按[[NORM_REF|建筑抗震设计规范|9.9.9]]，梁端配筋率应满足规定。";
            var resolution = await ResolveThenRepairAsync(database, text, selected, text);

            Assert.Equal(CitationState.Pending, resolution.State);
            Assert.Empty(resolution.Candidates);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task AggregateSourceIsNotSilentlyAttributedToConcreteStandard()
    {
        var database = await CreateLibraryAsync();
        try
        {
            // 聚合源“新规范CHM20230416”不映射到具体标准：即便库中 8.3.1 存在于已选规范，
            // 也不能把聚合引用升级为具体标准的已定位，且不得越过未勾选的规范范围。
            var selected = Selected("建筑结构荷载规范");
            var text = "按[[NORM_REF|新规范CHM20230416|8.3.1]]，梁端配筋率应满足规定。";
            var resolution = await ResolveThenRepairAsync(database, text, selected, text);

            Assert.NotEqual(CitationState.Resolved, resolution.State);
            Assert.Null(resolution.SourcePath);
            // 已选规范内无 8.3.1，且聚合源不被归因到未选标准 → 保持待核实。
            Assert.Equal(CitationState.Pending, resolution.State);
            Assert.Empty(resolution.Candidates);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task RepairNeverEscalatesToResolvedAndKeepsResolvedUntouched()
    {
        var database = await CreateLibraryAsync();
        try
        {
            var selected = Selected("建筑抗震设计规范");
            // 已有精确命中的引用（Resolved）不得被反查改动或降级。
            var resolvedText = "按[[NORM_REF|建筑抗震设计规范|6.2.13|1]]执行。";
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct(resolvedText);
            var resolved = await resolver.ResolveAsync(refs, selected);
            Assert.Equal(CitationState.Resolved, Assert.Single(resolved).State);

            var repair = new CitationRepairService(database);
            var kept = await repair.RepairAsync(resolved, resolvedText, selected);
            var keptResolution = Assert.Single(kept);
            Assert.Equal(CitationState.Resolved, keptResolution.State);
            Assert.Equal("c6213", keptResolution.Anchor);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task RepairWithoutCredibleCandidateKeepsPending()
    {
        var database = await CreateLibraryAsync();
        try
        {
            var selected = Selected("建筑抗震设计规范");
            var text = "按[[NORM_REF|建筑抗震设计规范|0.9.7]]执行。"; // 无任何本地依据
            var resolution = await ResolveThenRepairAsync(database, text, selected, text);

            Assert.Equal(CitationState.Pending, resolution.State);
            Assert.Empty(resolution.Candidates);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public async Task RepairLeavesNonStablePlainReferencesUntouched()
    {
        var database = await CreateLibraryAsync();
        try
        {
            // 普通文本引用（非 NORM_REF 稳定标记）不进入反查，保持原状（无标准限定为 Possible）。
            var selected = Selected("建筑抗震设计规范");
            var text = "请按第 6.2.13 条执行。";
            var resolver = new CitationResolver(database);
            var refs = CitationProtocolParser.ParseDistinct(text);
            var parsed = await resolver.ResolveAsync(refs, selected);

            var repair = new CitationRepairService(database);
            var kept = await repair.RepairAsync(parsed, text, selected);
            var keptResolution = Assert.Single(kept);
            Assert.Equal(CitationState.Possible, keptResolution.State); // 由 resolver 判定，未因反查改变
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }
}
