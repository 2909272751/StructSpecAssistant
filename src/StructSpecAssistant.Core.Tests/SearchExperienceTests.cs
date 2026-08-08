using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class SearchExperienceTests
{
    [Fact]
    public void DecisionQuestionsAlwaysCreateDefinitionConditionAndTableTasks()
    {
        var understanding = SearchExperienceService.Understand("\u7ea6\u675f\u8fb9\u7f18\u6784\u4ef6\u600e\u4e48\u5b9a");
        var tasks = StructuredEvidencePlanner.Build(understanding);

        Assert.Contains(tasks, task => task.Id == "universal-scope");
        Assert.Contains(tasks, task => task.Id == "universal-conditions");
        Assert.Contains(tasks, task => task.Id == "universal-table");
        Assert.Contains(tasks, task => task.Id == "universal-boundary");
    }

    [Fact]
    public void DecisionQuestionsReserveTableEvidenceBeforeGeneralClauses()
    {
        var candidates = Enumerable.Range(1, 8)
            .Select(index => new SearchResult(index, "S", $"T{index}", $"table {index}", "content/S/t.htm", $"t{index}", 100 - index, "Table"))
            .Concat(Enumerable.Range(20, 30)
                .Select(index => new SearchResult(index, "S", $"C{index}", "clause", "content/S/c.htm", $"c{index}", 1000 - index, "Clause")))
            .ToList();

        var selection = EvidenceBudgetPlanner.Select("\u7ea6\u675f\u8fb9\u7f18\u6784\u4ef6\u600e\u4e48\u5b9a", candidates);

        Assert.True(selection.Results.Take(6).Count(item => item.ContentKind == "Table") >= 4);
    }

    [Fact]
    public void ClauseFirstBalancingPreventsTablesFromFloodingFirstScreen()
    {
        var candidates = Enumerable.Range(1, 20)
            .Select(index => new SearchResult(index, "合集", $"表 {index}", $"表格 {index}",
                $"content/荷载规范/t{index}.htm", $"t{index}", 5000 - index, "Table"))
            .Concat(Enumerable.Range(101, 12)
                .Select(index => new SearchResult(index, "合集", $"5.1.{index - 100}", $"条文 {index}",
                    $"content/混凝土结构设计规范/c{index}.htm", $"c{index}", 1000 - index, "Clause")))
            .ToList();

        var understanding = SearchExperienceService.Understand("梁的构造要求");
        var balanced = SearchExperienceService.Balance(understanding, candidates, 10);

        Assert.True(balanced.Take(10).Count(item => item.ContentKind == "Clause") >= 7);
        Assert.Equal("Clause", balanced[0].ContentKind);
    }

    [Fact]
    public void StandardNameComesFromContentFolder()
    {
        var result = new SearchResult(1, "结构专业规范图集大全", "5.1.1", "正文",
            "content/混凝土结构设计规范[附条文说明]/chapter/1.htm", "c1", 1);

        Assert.Equal("混凝土结构设计规范[附条文说明]", result.StandardName);
    }

    [Fact]
    public void ImportedHtmlAlwaysDeclaresUtf8()
    {
        var html = HtmlDocumentEncoding.EnsureUtf8Meta("<html><body>梁的构造要求</body></html>");

        Assert.Contains("charset=\"utf-8\"", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("梁的构造要求", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("5.1.1 条规定是什么", QueryIntent.ExactClause)]
    [InlineData("住宅楼面活荷载标准值多少", QueryIntent.NumericValue)]
    [InlineData("梁有哪些构造要求", QueryIntent.ConstructionSummary)]
    [InlineData("公式中的变量是什么", QueryIntent.Formula)]
    public void UnderstandsEngineeringQuestionIntent(string question, QueryIntent intent)
    {
        Assert.Equal(intent, SearchExperienceService.Understand(question).Intent);
    }

    [Fact]
    public void QuestionRouterKeepsExactClauseFastAndBroadChecklistDeep()
    {
        var exact = QuestionModeRouter.Plan(SearchExperienceService.Understand("5.1.1 的规定是什么"));
        var broad = QuestionModeRouter.Plan(SearchExperienceService.Understand("梁的构造要求全部列出来并核查"));

        Assert.Equal(QuestionRoute.Fast, exact.Route);
        Assert.Equal(0, exact.MaxStructuredTasks);
        Assert.Equal(QuestionRoute.Deep, broad.Route);
        Assert.True(broad.MaxStructuredTasks >= 6);
        Assert.True(broad.EvidenceBudget >= 16);
    }

    [Fact]
    public void BareBeamQuestionCreatesGeneralCalculationNoteBranches()
    {
        var understanding = SearchExperienceService.Understand("梁怎么设计");
        var plan = EngineeringQuestionPlanner.Build(understanding.EffectiveQuestion);

        Assert.True(understanding.IsBroad);
        Assert.Equal(QuestionSpecificity.Broad, plan.Specificity);
        Assert.Contains(plan.Branches, item => item.Id == "beam-types");
        Assert.Contains(plan.Branches, item => item.Id == "beam-uls" && item.FormulaWhenInputsMissing);
        Assert.Contains(plan.Branches, item => item.Id == "beam-sls");
        Assert.Contains(plan.Branches, item => item.Id == "beam-seismic");
        Assert.Contains(plan.MissingInputs, item => item.Contains("抗震等级", StringComparison.Ordinal));
        Assert.True(plan.RefinementPrompts.Count is > 0 and <= 3);
    }

    [Fact]
    public void CantileverBeamQuestionAddsSpecialChecksWithoutColumnOnlyConcepts()
    {
        var plan = EngineeringQuestionPlanner.Build("高层混凝土悬臂梁，三级抗震，怎么设计");

        Assert.Equal("悬臂梁", plan.Subject);
        Assert.Equal(QuestionSpecificity.Specific, plan.Specificity);
        Assert.Contains(plan.Branches, item => item.Id == "cantilever-special");
        Assert.DoesNotContain(plan.Branches, item => item.Label.Contains("轴压比", StringComparison.Ordinal));
    }

    [Fact]
    public void GenericBeamStaysBroadWhenProjectConditionsAreAppended()
    {
        var plan = EngineeringQuestionPlanner.Build("梁怎么设计\n项目已知条件：C30 混凝土；7 度设防");

        Assert.Equal(QuestionSpecificity.Broad, plan.Specificity);
        Assert.Contains(plan.Branches, item => item.Id == "beam-types");
        Assert.DoesNotContain(plan.MissingInputs, item => item == "材料强度和设计参数");
    }

    [Fact]
    public void RetrievalCacheRespectsScopeAndExpires()
    {
        var cache = new AiRetrievalCache(TimeSpan.Zero);
        var key = AiRetrievalCache.CreateKey("梁构造", null, new HashSet<string>(["混凝土结构设计规范"]), AiSearchScopeMode.SelectedOnly, 80, true);
        var understanding = SearchExperienceService.Understand("梁构造");
        cache.Store(key, new(new SearchExperience(understanding, [], new Dictionary<string, IReadOnlyList<SearchResult>>(), [], [], []), [], [], 0));

        Assert.False(cache.TryGet(key, out _));
    }

    [Fact]
    public void OrganizesAndProtectsExactEvidence()
    {
        var exact = new SearchResult(1, "荷载规范", "5.1.1", "住宅楼面活荷载标准值为 2.0 kN/m²。", "a.htm", "c1", 100000, "Clause", true, "精确条文号");
        var table = new SearchResult(2, "荷载规范", "表5.1.1", "|住宅|2.0|", "a.htm", "table", 300, "Table", true, "全文关键词");
        var experience = SearchExperienceService.Organize(SearchExperienceService.Understand("住宅楼面活荷载多少"), [exact, table], []);
        Assert.Equal(exact.Id, experience.Results[0].Id);
        Assert.NotEmpty(experience.TopicGroups);
        Assert.NotEmpty(experience.CoverageNotes);
    }

    [Fact]
    public async Task WorkspacePersistsLocalUserState()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.WorkspaceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new UserWorkspaceStore(Path.Combine(root, "workspace.sqlite"));
            await store.InitializeAsync();
            await store.SaveProjectProfileAsync("测试工程", "三级抗震；C30 混凝土");
            await store.AddHistoryAsync(new WorkspaceHistory("梁构造要求", "ConstructionSummary", "测试", DateTimeOffset.UtcNow));
            await store.UpsertChecklistAsync(new ChecklistItem("x", "检查梁端锚固", "待确认", "Clause:1:a:b", DateTimeOffset.UtcNow));
            Assert.Equal("测试工程", (await store.GetProjectProfileAsync())?.Name);
            Assert.Single(await store.GetHistoryAsync());
            Assert.Single(await store.GetChecklistAsync());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task WorkspacePersistsStandardScopeAndOrdering()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.WorkspaceTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var store = new UserWorkspaceStore(Path.Combine(root, "workspace.sqlite"));
            await store.InitializeAsync();
            await store.SaveStandardPreferenceAsync(new(
                "建筑结构荷载规范", true, true, 2, 7, DateTimeOffset.Parse("2026-07-24T00:00:00Z")));
            await store.SaveSearchPreferencesAsync(new(
                SearchScopeMode.SelectedStandards,
                AiSearchScopeMode.SelectedFirstThenAll,
                StandardSortMode.Custom));

            var standard = Assert.Single(await store.GetStandardPreferencesAsync());
            Assert.True(standard.IsSelected);
            Assert.True(standard.IsPinned);
            Assert.Equal(7, standard.UseCount);
            var search = await store.GetSearchPreferencesAsync();
            Assert.Equal(SearchScopeMode.SelectedStandards, search.ManualScope);
            Assert.Equal(StandardSortMode.Custom, search.SortMode);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task SearchScopeFiltersBeforeBalancing()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.SearchScopeTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
            await database.InitializeAsync();
            await database.ReplacePageAsync(
                "建筑结构荷载规范", "测试", "5", "content/建筑结构荷载规范/load.html",
                [("5.1.1", "住宅楼面均布活荷载标准值为 2.0 kN/m²。", "load", false)], sourceRole: SourceRole.Normative);
            await database.ReplacePageAsync(
                "混凝土结构设计规范", "测试", "8", "content/混凝土结构设计规范/concrete.html",
                [("8.1.1", "住宅结构混凝土梁应符合构造规定。", "concrete", false)], sourceRole: SourceRole.Normative);

            var results = await database.SearchWithExperienceAsync(
                "住宅",
                null,
                20,
                new HashSet<string>(["建筑结构荷载规范"], StringComparer.Ordinal));

            Assert.NotEmpty(results.Results);
            Assert.All(results.Results, result => Assert.Equal("建筑结构荷载规范", result.StandardName));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task AiRetrievalCanPreferSelectionAndStillSupplementOtherStandards()
    {
        var root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.AiRetrievalTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var database = new LibraryDatabase(Path.Combine(root, "library.sqlite"));
            await database.InitializeAsync();
            await database.ReplacePageAsync(
                "工程结构通用规范", "测试", "2", "content/工程结构通用规范/general.html",
                [("2.1.1", "结构设计应符合安全性和耐久性要求。", "general", false)], sourceRole: SourceRole.Normative);
            await database.ReplacePageAsync(
                "混凝土结构设计规范", "测试", "8", "content/混凝土结构设计规范/beam.html",
                [("8.5.1", "混凝土梁纵向钢筋和箍筋应符合构造要求。", "beam", false)], sourceRole: SourceRole.Normative);
            var selected = new HashSet<string>(["工程结构通用规范"], StringComparer.Ordinal);
            var retriever = new AiEvidenceRetriever(database);

            var selectedOnly = await retriever.RetrieveAsync(
                "梁的构造要求", null, selected, AiSearchScopeMode.SelectedOnly, 20);
            Assert.All(selectedOnly.EvidenceCandidates,
                result => Assert.Equal("工程结构通用规范", result.StandardName));

            var supplemented = await retriever.RetrieveAsync(
                "梁的构造要求", null, selected, AiSearchScopeMode.SelectedFirstThenAll, 20);
            Assert.Contains(supplemented.EvidenceCandidates,
                result => result.StandardName == "混凝土结构设计规范");
            Assert.True(supplemented.OutsideSelectedCount > 0);
            Assert.Contains(supplemented.Trace, item => item.Stage == "跨规范补充");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void MarkdownTableCreatesSortableRows()
    {
        var view = MarkdownTableParser.Parse("| 类别 | 标准值 |\n|---|---:|\n| 住宅 | 2.0 |");
        var table = Assert.IsType<System.Data.DataTable>(view.Table);
        Assert.Equal(2, table.Columns.Count);
        Assert.Single(table.Rows);
        Assert.Equal("2.0", table.Rows[0]["标准值"]);
    }
}
