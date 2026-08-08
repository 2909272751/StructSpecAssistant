namespace StructSpecAssistant.Core;

public sealed record ClauseRecord(
    long Id,
    string DocumentName,
    string DocumentVersion,
    string Chapter,
    string ClauseNo,
    string Body,
    string SourcePath,
    string Anchor,
    bool NeedsReview);

public sealed record SearchResult(
    long Id,
    string DocumentName,
    string ClauseNo,
    string Body,
    string SourcePath,
    string Anchor,
    double Score,
    string ContentKind = "Clause",
    bool CanUseAsAiEvidence = true,
    string MatchReason = "关键词",
    SourceRole SourceRole = SourceRole.Unknown)
{
    public string StandardName => StandardIdentity.FromSourcePath(SourcePath, DocumentName);

    public string TypeLabel => ContentKind switch
    {
        "Clause" => "条文",
        "Table" => "表格",
        "Formula" => "公式",
        "Figure" => "公式/图片",
        _ => "说明页"
    };

    public string DisplayTitle => ContentKind switch
    {
        "ResourceCatalogue" => "图集与 PDF 资源目录",
        "DocumentFrontMatter" => "前言 / 修订说明",
        "SupplementaryContent" => "附录 / 说明资料",
        "NeedsParserRule" => "待补解析规则",
        "SystemPlaceholder" => "系统占位页",
        _ => ClauseNo
    };
}

public sealed record StandardDocument(
    string Key,
    string Name,
    int PageCount,
    int ClauseCount,
    int TableCount,
    int FormulaCount,
    string FirstSourcePath);

public enum StandardSortMode
{
    Recommended,
    RecentlyUsed,
    FrequentlyUsed,
    Name,
    Custom
}

public enum SearchScopeMode
{
    AllStandards,
    SelectedStandards
}

public enum AiSearchScopeMode
{
    SelectedOnly,
    SelectedFirstThenAll
}

public sealed record StandardPreference(
    string StandardKey,
    bool IsSelected,
    bool IsPinned,
    int CustomOrder,
    int UseCount,
    DateTimeOffset? LastUsedUtc);

public sealed record SearchPreferences(
    SearchScopeMode ManualScope,
    AiSearchScopeMode AiScope,
    StandardSortMode SortMode,
    bool IncludeExplanation = false,
    bool IncludeRevisionHistory = false);

public sealed record AiRetrievalTrace(
    string Stage,
    string Detail,
    int EvidenceCount,
    SearchResult? Evidence = null);

/// <summary>One deterministic local-evidence task in the structured answer plan.</summary>
public sealed record EvidenceRetrievalTask(
    string Id,
    string Label,
    string Detail,
    string Query);

public sealed record AiRetrievalResult(
    SearchExperience Experience,
    IReadOnlyList<SearchResult> EvidenceCandidates,
    IReadOnlyList<AiRetrievalTrace> Trace,
    int OutsideSelectedCount);

public sealed record ReadingPage(
    string SourcePath,
    string Title,
    string StandardName,
    int Position,
    int Total);

public sealed record StandardChapter(
    string Key,
    string Title,
    string Range,
    string FirstSourcePath,
    string Anchor,
    int ClauseCount)
{
    public string DisplayTitle => string.IsNullOrWhiteSpace(Range)
        ? Title
        : $"{Title}  {Range}";
}

public sealed record CompiledReaderDocument(
    string StandardKey,
    string StandardName,
    string FileName,
    int PageCount,
    long ByteLength);

public static class StandardIdentity
{
    public static string FromSourcePath(string? sourcePath, string? fallback = null)
    {
        var parts = (sourcePath ?? string.Empty)
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && string.Equals(parts[0], "content", StringComparison.OrdinalIgnoreCase))
            return Uri.UnescapeDataString(parts[1]);
        if (parts.Length == 2 && string.Equals(parts[0], "content", StringComparison.OrdinalIgnoreCase))
            return "其他说明与目录";
        if (parts.Length > 1)
            return Uri.UnescapeDataString(parts[0]);
        return string.IsNullOrWhiteSpace(fallback) ? "未命名规范" : fallback.Trim();
    }

    public static string KeyFromSourcePath(string? sourcePath, string? fallback = null) =>
        FromSourcePath(sourcePath, fallback);
}

public sealed record SemanticIndexProgress(string Stage, int Current, int Total, string Detail);

public sealed record EvidenceSelection(
    IReadOnlyList<SearchResult> Results,
    int RequestedCount,
    int EstimatedTokens,
    string Scope);

public enum QueryIntent
{
    General,
    ExactClause,
    NumericValue,
    ConstructionSummary,
    Formula,
    Comparison,
    Checklist
}

public sealed record QueryUnderstanding(
    QueryIntent Intent,
    string EffectiveQuestion,
    IReadOnlyList<string> RequiredConditions,
    bool IsBroad,
    bool UsedConversationContext);

public enum EngineeringQuestionDomain
{
    General,
    MemberDesign,
    LoadDesign,
    SeismicDesign,
    FoundationDesign,
    ConnectionDesign
}

public enum QuestionSpecificity
{
    Broad,
    Scoped,
    Specific
}

/// <summary>
/// One engineering-design direction that must be considered before an answer is
/// composed. It is a reasoning outline, not a source or an engineering conclusion.
/// </summary>
public sealed record EngineeringDesignBranch(
    string Id,
    string Label,
    string Purpose,
    string RetrievalQuery,
    bool FormulaWhenInputsMissing = false);

/// <summary>
/// Local deterministic guardrails for the remote model. The model is expected to
/// synthesize the supplied evidence through these branches instead of merely
/// paraphrasing the highest-ranked search hits.
/// </summary>
public sealed record EngineeringQuestionPlan(
    string Subject,
    EngineeringQuestionDomain Domain,
    QuestionSpecificity Specificity,
    IReadOnlyList<EngineeringDesignBranch> Branches,
    IReadOnlyList<string> MissingInputs,
    IReadOnlyList<string> RefinementPrompts,
    bool PreferFormulaWhenInputsMissing,
    string Summary);

/// <summary>Controls retrieval breadth before any remote answer generation.</summary>
public enum QuestionRoute
{
    Fast,
    Standard,
    Deep
}

public sealed record QuestionRoutePlan(
    QuestionRoute Route,
    int CandidateLimit,
    int MaxStructuredTasks,
    int EvidenceBudget,
    bool AllowSupplementarySearch,
    bool RequiresCoverageGate);

public sealed record SearchExperience(
    QueryUnderstanding Understanding,
    IReadOnlyList<SearchResult> Results,
    IReadOnlyDictionary<string, IReadOnlyList<SearchResult>> TopicGroups,
    IReadOnlyList<SearchResult> LinkedEvidence,
    IReadOnlyList<string> CoverageNotes,
    IReadOnlyList<string> ConflictNotes);

public sealed record GroundedFact(string Label, string Value, string? Unit, string? Conditions, string CitationId);

public enum PageKind
{
    DocumentFrontMatter,
    SupplementaryContent,
    ResourceCatalogue,
    SystemPlaceholder,
    NeedsParserRule
}

public sealed record PageRecord(
    long Id,
    string DocumentName,
    string Title,
    string PlainText,
    string SourcePath,
    PageKind Kind,
    string Reason);

public sealed record EvidencePageRef(string DocumentName, string DocumentVersion, string SourcePath);

public sealed record FallbackFigureRef(string DocumentName, string DocumentVersion, string SourcePath, string Anchor, string ImagePath, string Caption, string FigureKind, string RecognitionStatus);

/// <summary>One content-addressed local evidence job. Multiple figures may share one job.</summary>
public sealed record EvidenceJob(
    string ContentHash,
    string FigureKind,
    string ImagePath,
    string State,
    int Attempts,
    string? LeaseToken,
    DateTimeOffset? LeaseExpiresUtc,
    string? LastError,
    double? Confidence);

public sealed record EvidenceQueueSummary(
    int Figures,
    int UniqueArtifacts,
    int Pending,
    int Running,
    int Completed,
    int NeedsCodexReview,
    int MissingSource);

public sealed record TableRecord(
    string Title,
    string SourcePath,
    string Anchor,
    string Markdown,
    string PlainText);

public enum FigureKind
{
    Formula,
    TableImage,
    Diagram,
    GenericImage
}

public sealed record FigureRecord(
    FigureKind Kind,
    string Caption,
    string SourcePath,
    string Anchor,
    string ImagePath,
    string? RelatedClauseAnchor,
    string? Latex = null,
    double? RecognitionConfidence = null,
    string RecognitionStatus = "Uncompiled");

public sealed record ImportOptions(
    string SourceChmPath,
    string LibraryPath,
    string DocumentName,
    string DocumentVersion,
    int? MaxPages = null,
    bool UseV2EvidenceLedger = false);

public sealed record ImportProgress(string Stage, int Current, int Total, string? Detail = null);

public sealed record ImportReport(
    int PagesProcessed,
    int ClausesImported,
    int PagesNeedingReview,
    int ResourceCatalogues,
    int FrontMatterPages,
    int SystemPlaceholders,
    int TablesImported,
    int FiguresImported,
    string LibraryPath);

public enum AiProtocol
{
    OpenAiResponses,
    OpenAiChatCompletions,
    AnthropicMessages,
    GeminiGenerateContent
}

public sealed record AiProviderProfile(
    string Name,
    AiProtocol Protocol,
    Uri Endpoint,
    string Model,
    string ApiKeySecretName,
    string? ApiVersion = null);

/// <summary>AI evidence with an exact local navigation target.</summary>
public sealed record EvidenceSnippet(
    string CitationId,
    string ClauseNo,
    string DocumentName,
    string SourcePath,
    string Anchor,
    string Body,
    bool IsOutsideSelectedScope = false,
    string ContentKind = "Clause");

public static class EvidenceCitationId
{
    // Database ids are only unique within their table. Include the content kind and
    // exact source target so a clause/table/figure collision cannot mis-cite an answer.
    public static string Create(SearchResult result) => $"{result.ContentKind}:{result.Id}:{result.SourcePath}:{result.Anchor}";
}

public sealed record GroundedAnswerRequest(
    string Question,
    IReadOnlyList<EvidenceSnippet> Evidence,
    AiAnswerMode Mode = AiAnswerMode.Quick,
    IReadOnlyList<string>? MissingConditions = null,
    EngineeringQuestionPlan? DesignPlan = null,
    AiAnswerStage Stage = AiAnswerStage.Grounded,
    IReadOnlyList<string>? AllowedStandardNames = null,
    string? PromptAppendix = null,
    string? PromptTemplate = null,
    bool LightweightDirectChat = false);

/// <summary>Drafts may use the model's engineering reasoning, but only grounded
/// answers may claim local normative support or expose source navigation.</summary>
public enum AiAnswerStage
{
    Draft,
    Grounded
}

/// <summary>Controls answer presentation without changing the evidence boundary.</summary>
public enum AiAnswerMode
{
    Quick,
    Checklist,
    Comparison
}

public sealed record GroundedAnswer(
    string Conclusion,
    IReadOnlyList<string> CitationIds,
    string? Conditions,
    string? Risks,
    IReadOnlyList<GroundedFact>? Facts = null,
    IReadOnlyList<GroundedAnswerPoint>? Points = null,
    string? Title = null,
    IReadOnlyList<GroundedAnswerSection>? Sections = null,
    IReadOnlyList<GroundedFormulaItem>? Formulas = null,
    IReadOnlyList<GroundedChecklistRow>? Checklist = null,
    IReadOnlyList<string>? MissingInputs = null,
    IReadOnlyList<string>? RefinementPrompts = null,
    IReadOnlyList<string>? UnmatchedCitationIds = null,
    string? RawModelOutput = null);

/// <summary>A short actionable conclusion tied to one exact evidence citation.</summary>
public sealed record GroundedAnswerPoint(
    string Text,
    string CitationId,
    string? Label = null,
    IReadOnlyList<string>? CitationIds = null,
    string? SupportStatus = null);

public sealed record GroundedAnswerSection(
    string Title,
    IReadOnlyList<GroundedAnswerPoint> Points);

public sealed record GroundedFormulaItem(
    string Title,
    string Latex,
    string? Variables,
    string? Conditions,
    IReadOnlyList<string> CitationIds);

public sealed record GroundedChecklistRow(
    string Item,
    string Requirement,
    string? Conditions,
    string Status,
    IReadOnlyList<string> CitationIds);

public sealed record StructuredBackfillProgress(int TablesMaterialized, int FormulasMaterialized);
public sealed record StandardMetadataBackfillProgress(int StandardsMaterialized, int SectionsMaterialized, int AggregateSourcesFlagged);
