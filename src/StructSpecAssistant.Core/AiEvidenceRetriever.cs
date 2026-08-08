namespace StructSpecAssistant.Core;

/// <summary>
/// Bounded local retrieval plan used before an AI request. Local lookup stays local;
/// only a compact, selected evidence set is ever sent to the configured provider.
/// </summary>
public sealed class AiEvidenceRetriever(LibraryDatabase database)
{
    private readonly AiRetrievalCache _cache = new();

    public async Task<AiRetrievalResult> RetrieveAsync(
        string question,
        string? previousQuestion,
        IReadOnlySet<string> selectedStandards,
        AiSearchScopeMode scopeMode,
        int candidateLimit = 80,
        IProgress<AiRetrievalTrace>? progress = null,
        CancellationToken cancellationToken = default,
        bool useStructuredPlan = false)
    {
        var trace = new List<AiRetrievalTrace>();
        var cacheKey = AiRetrievalCache.CreateKey(question, previousQuestion, selectedStandards, scopeMode, candidateLimit, useStructuredPlan);
        if (_cache.TryGet(cacheKey, out var cached))
        {
            var hit = new AiRetrievalTrace("本地证据缓存", "复用本次库会话中已核对的本地检索结果", cached.EvidenceCandidates.Count);
            progress?.Report(hit);
            return cached with { Trace = cached.Trace.Concat([hit]).ToList() };
        }
        var plannedUnderstanding = SearchExperienceService.Understand(question, previousQuestion);
        var route = QuestionModeRouter.Plan(plannedUnderstanding);
        var effectiveCandidateLimit = route.Route == QuestionRoute.Fast
            ? Math.Min(candidateLimit, route.CandidateLimit)
            : Math.Max(candidateLimit, route.CandidateLimit);
        var plan = useStructuredPlan && route.MaxStructuredTasks > 0
            ? StructuredEvidencePlanner.Build(plannedUnderstanding).Take(route.MaxStructuredTasks + 1).ToList()
            : [];
        void Report(string stage, string detail, int count)
        {
            var item = new AiRetrievalTrace(stage, detail, count);
            trace.Add(item);
            progress?.Report(item);
        }
        void ReportCandidates(string stage, IEnumerable<SearchResult> candidates)
        {
            var count = 0;
            foreach (var candidate in candidates)
            {
                count++;
                progress?.Report(new AiRetrievalTrace(stage, "\u5df2\u5b9a\u4f4d\u5019\u9009\u8bc1\u636e", count, candidate));
            }
        }

        Report("问答路由", $"{route.Route}：候选 {effectiveCandidateLimit}，补充任务最多 {route.MaxStructuredTasks}，证据包预算 {route.EvidenceBudget}", route.EvidenceBudget);
        if (plan.Count > 0)
            Report("取证计划已生成", string.Join(" → ", plan.Select(item => item.Label)), plan.Count);

        progress?.Report(new AiRetrievalTrace("开始本地取证", "正在并行检索条文、表格和公式", 0));
        var primaryTask = selectedStandards.Count > 0
            ? database.SearchWithExperienceAsync(question, previousQuestion, effectiveCandidateLimit, selectedStandards, cancellationToken)
            : database.SearchWithExperienceAsync(question, previousQuestion, effectiveCandidateLimit, cancellationToken);
        var supplementaryTask = selectedStandards.Count > 0 && scopeMode == AiSearchScopeMode.SelectedFirstThenAll && route.AllowSupplementarySearch
            ? database.SearchWithExperienceAsync(question, previousQuestion, effectiveCandidateLimit, cancellationToken)
            : null;
        var plannedTasks = plan.Skip(1).Select(task => selectedStandards.Count > 0
            ? database.SearchWithExperienceAsync(task.Query, null, Math.Max(24, effectiveCandidateLimit / 2), selectedStandards, cancellationToken)
            : database.SearchWithExperienceAsync(task.Query, null, Math.Max(24, effectiveCandidateLimit / 2), cancellationToken)).ToArray();

        var primary = await primaryTask;
        ReportCandidates("\u9996\u8f6e\u547d\u4e2d", primary.Results.Take(8));
        Report(
            selectedStandards.Count > 0 ? "已检索勾选规范" : "已检索全库",
            selectedStandards.Count > 0
                ? $"在 {selectedStandards.Count} 本已勾选规范中找到候选证据"
                : "当前未限定规范，已完成全库候选检索",
            primary.Results.Count);

        var merged = primary.Results.ToDictionary(
            item => $"{item.ContentKind}:{item.Id}", item => item, StringComparer.Ordinal);
        if (plannedTasks.Length > 0)
        {
            var plannedResults = await Task.WhenAll(plannedTasks);
            foreach (var plannedResult in plannedResults)
                ReportCandidates("\u4e13\u9898\u547d\u4e2d", plannedResult.Results.Take(4));
            var added = 0;
            foreach (var result in plannedResults.SelectMany(item => item.Results))
            {
                if (merged.TryAdd($"{result.ContentKind}:{result.Id}", result with
                    { Score = result.Score - 35, MatchReason = $"{result.MatchReason} + 子任务取证" }))
                    added++;
            }
            Report("子任务取证完成", $"已完成 {plannedTasks.Length} 个专项检索任务", added);
        }
        var outsideSelected = 0;
        if (supplementaryTask is not null)
        {
            var supplementary = await supplementaryTask;
            foreach (var result in supplementary.Results)
            {
                var key = $"{result.ContentKind}:{result.Id}";
                if (merged.ContainsKey(key)) continue;
                merged[key] = result with
                {
                    Score = result.Score - 180,
                    MatchReason = $"{result.MatchReason} + 勾选范围外补充"
                };
                if (!selectedStandards.Contains(result.StandardName)) outsideSelected++;
            }
            Report("跨规范补充", "补齐其他规范中的并行强制要求、参数表和计算公式", outsideSelected);
        }

        var structuredEvidence = merged.Values
            .Where(item => item.ContentKind is "Table" or "Formula" or "Figure")
            .OrderByDescending(item => item.Score)
            .Take(Math.Min(8, route.EvidenceBudget))
            .ToList();
        var contextBatches = await Task.WhenAll(structuredEvidence.Select(item =>
            database.GetSourceClauseContextAsync(item.SourcePath, 8, cancellationToken)));
        var contextAdded = 0;
        foreach (var context in contextBatches.SelectMany(items => items))
        {
            if (selectedStandards.Count > 0 && scopeMode == AiSearchScopeMode.SelectedOnly &&
                !selectedStandards.Contains(context.StandardName)) continue;
            if (merged.TryAdd($"{context.ContentKind}:{context.Id}", context)) contextAdded++;
        }
        Report("已补齐图表上下文", "并行补齐同页适用条文，避免孤立解释数值或公式", contextAdded);

        var understanding = primary.Understanding;
        var ranked = merged.Values
            .OrderByDescending(item => selectedStandards.Contains(item.StandardName))
            .ThenByDescending(item => AiKindBonus(understanding.Intent, item.ContentKind))
            .ThenByDescending(item => item.Score)
            .ToList();
        outsideSelected = selectedStandards.Count == 0 ? 0 : ranked.Count(item => !selectedStandards.Contains(item.StandardName));
        var clauses = ranked.Count(item => item.ContentKind == "Clause");
        var tables = ranked.Count(item => item.ContentKind == "Table");
        var formulas = ranked.Count(item => item.ContentKind is "Formula" or "Figure" && item.CanUseAsAiEvidence);
        Report("证据已整理", $"条文 {clauses}，表格 {tables}，可用公式 {formulas}；将按问题类型压缩发送", ranked.Count);

        var sufficiency = EvidenceSufficiencyGate.Evaluate(understanding, ranked);
        Report(
            sufficiency.IsSufficient ? "证据覆盖通过" : "证据覆盖仍有缺口",
            sufficiency.IsSufficient ? "已具备生成可核验答案的基础证据" : string.Join("；", sufficiency.MissingDirections),
            sufficiency.MissingDirections.Count);

        var linked = primary.LinkedEvidence.Where(item => merged.ContainsKey($"{item.ContentKind}:{item.Id}")).ToList();
        var retrievalResult = new AiRetrievalResult(SearchExperienceService.Organize(understanding, ranked, linked), ranked, trace, outsideSelected);
        _cache.Store(cacheKey, retrievalResult);
        return retrievalResult;
    }

    private static int AiKindBonus(QueryIntent intent, string contentKind) =>
        (intent, contentKind) switch
        {
            (_, "Clause") => 500,
            (QueryIntent.NumericValue, "Table") => 650,
            (QueryIntent.Formula, "Formula") => 650,
            (QueryIntent.Formula, "Figure") => 650,
            (_, "Table") => 160,
            (_, "Formula") => 120,
            (_, "Figure") => 120,
            _ => 0
        };
}
