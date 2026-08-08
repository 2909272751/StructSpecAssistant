using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;
using StructSpecAssistant.Core;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace StructSpecAssistant.App;

public partial class MainWindow : Window
{
    private readonly string _userLibraryPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StructSpecAssistant", "Library");
    private string _libraryPath;
    private readonly ObservableCollection<SearchResult> _results = [];
    private readonly ObservableCollection<SearchResult> _relatedEvidence = [];
    private readonly ObservableCollection<StandardDocument> _standards = [];
    private readonly ObservableCollection<StandardListEntry> _standardEntries = [];
    private readonly ObservableCollection<StandardChapter> _chapters = [];
    private readonly ObservableCollection<AnswerCitationCard> _answerCitations = [];
    private readonly ObservableCollection<GroundedFact> _answerFacts = [];
    private readonly ObservableCollection<AnswerPointCard> _answerPoints = [];
    private readonly ObservableCollection<GroundedFormulaItem> _answerFormulas = [];
    private readonly ObservableCollection<GroundedChecklistRow> _answerChecklist = [];
    private readonly ObservableCollection<string> _refinementPrompts = [];
    private readonly ObservableCollection<AiRetrievalTrace> _aiWorkItems = [];
    private readonly ObservableCollection<SearchResult> _preparedEvidence = [];
    private readonly ObservableCollection<WorkspaceBookmark> _bookmarks = [];
    private readonly ObservableCollection<WorkspaceHistory> _history = [];
    private readonly ObservableCollection<ChecklistItem> _checklist = [];
    private readonly ObservableCollection<KnowledgeCardSummary> _knowledgeCards = [];
    private readonly ObservableCollection<KnowledgeEvidenceReference> _knowledgeEvidence = [];
    private readonly ObservableCollection<string> _directChatHistory = [];
    private readonly ObservableCollection<DirectChatRefCard> _directChatRefs = [];
    private CancellationTokenSource? _directChatCancellation;
    private int _directChatOperationId;
    private const int MaxDirectChatHistoryTurns = 6;
    // The test build reads the same ready library, but keeps its settings, prompt
    // experiments and history away from the production app.
    private readonly ProtectedAiProfileStore _aiProfileStore = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StructSpecAssistant-Test"));
    private readonly UserWorkspaceStore _workspaceStore = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StructSpecAssistant-Test", "workspace.sqlite"));
    private readonly KnowledgeVaultStore _knowledgeVault = new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StructSpecAssistant-Test", "KnowledgeVault"));
    private KnowledgeCard? _selectedKnowledgeCard;
    private LibraryDatabase? _database;
    private AiEvidenceRetriever? _aiEvidenceRetriever;
    private AiRetrievalResult? _preparedAiRetrieval;
    private string? _preparedAiQuestion;
    private HashSet<string>? _preparedAiScope;
    private AiSearchScopeMode _preparedAiScopeMode;
    private string? _lastPipelineStage;
    private const string PromptAppendixSettingKey = "AiDebugPromptAppendix";
    private const string PromptTemplateSettingKey = "AiDebugPromptTemplate";
    private IReadOnlyList<SearchResult> _lastSearch = [];
    private SearchExperience? _lastExperience;
    private EngineeringQuestionPlan? _lastEngineeringPlan;
    private string? _lastQuestion;
    private readonly List<SearchResult> _comparisonSelection = [];
    private CancellationTokenSource? _searchCancellation;
    private int _searchOperationId;
    private CancellationTokenSource? _askCancellation;
    private int _askOperationId;
    private readonly ContinuousReaderCompiler _readerCompiler = new();
    private ReaderCatalog? _readerCatalog;
    private ICollectionView? _standardsView;
    private ListCollectionView? _scopeView;
    private string _readerCacheRoot = string.Empty;
    private string? _currentStandardKey;
    private bool _readerDocumentReady;
    private bool _showOriginalPages;
    private int _readerNavigationVersion;
    private CancellationTokenSource? _readerNavigationCancellation;
    private bool _formulaPreviewInitialized;
    private bool _directChatRendererInitialized;
    private bool _directChatRendererReady;
    private readonly List<(string Json, bool IsStreamSnapshot)> _directChatPendingMessages = [];
    private (string Text, IReadOnlyList<CitationResolution> Resolutions)? _lastDirectChatRender;
    private System.Windows.Threading.DispatcherTimer? _directChatStreamTimer;
    private string _lastSentStreamHtml = string.Empty;
    // 渲染器尚未 ready/进程失败时的最近流式原文与降级显示标志（SPEC 3.2：任何情况不白屏）。
    private string _directChatStreamRaw = string.Empty;
    private bool _directChatStreamFallbackShown;
    // 完成状态延迟写入：只在呈现端确认显示富文本（rendered 回执）后显示（SPEC 3.5）。
    private string? _pendingDirectChatCompletion;
    private bool _aiWorkspaceActive;
    private const double AiEvidencePanelWidth = 520;
    // 答案区最小可读宽度：展开原文栏时动态压缩 Reader，不允许答案被挤压到不可读（SPEC 2.3）。
    private const double MinAiAnswerWidth = 420;
    private IReadOnlyList<CitationResolution> _directChatResolutions = [];
    private long _directChatRenderVersion;
    private bool _loadingPreferences;
    private bool _syncingReaderSelection;
    private readonly Dictionary<string, int> _currentPagePositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(StandardChapter Chapter, int Position)> _currentChapterPositions = [];
    private int _currentReaderPageCount;
    private CoreWebView2Environment? _webViewEnvironment;
    private SearchPreferences _searchPreferences = new(
        SearchScopeMode.AllStandards,
        AiSearchScopeMode.SelectedFirstThenAll,
        StandardSortMode.Recommended);

    private static readonly string[] RecommendedStandardNames =
    [
        "工程结构通用规范",
        "建筑结构荷载规范",
        "混凝土结构设计规范",
        "钢结构设计标准",
        "建筑抗震设计规范",
        "建筑地基基础设计规范",
        "高层建筑混凝土结构技术规程"
    ];
    private static readonly JsonSerializerOptions ReaderMessageJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public MainWindow()
    {
        _libraryPath = ResolveLibraryPath();
        InitializeComponent();
        Title = "结构规范助手 - 测试版";
        // 默认入口：AI 问答工作台（不再默认进入检索与阅读页）。
        SetWorkspace(isAiWorkspace: true);
        ResultsList.ItemsSource = _results;
        RelatedEvidenceList.ItemsSource = _relatedEvidence;
        _standardsView = CollectionViewSource.GetDefaultView(_standardEntries);
        _standardsView.Filter = FilterStandard;
        if (_standardsView is ListCollectionView listView)
            listView.CustomSort = new StandardEntryComparer(StandardSortMode.Recommended);
        StandardsList.ItemsSource = _standardsView;
        ChapterTree.ItemsSource = _chapters;
        AnswerCitationsList.ItemsSource = _answerCitations;
        AnswerFactsList.ItemsSource = _answerFacts;
        AnswerPointsList.ItemsSource = _answerPoints;
        AnswerFormulasList.ItemsSource = _answerFormulas;
        AnswerChecklistGrid.ItemsSource = _answerChecklist;
        RefinementPromptsList.ItemsSource = _refinementPrompts;
        AiWorkItemsList.ItemsSource = _aiWorkItems;
        PreparedEvidenceList.ItemsSource = _preparedEvidence;
        AiLiveEvidenceList.ItemsSource = _preparedEvidence;
        BookmarksList.ItemsSource = _bookmarks;
        HistoryList.ItemsSource = _history;
        ChecklistList.ItemsSource = _checklist;
        KnowledgeCardsList.ItemsSource = _knowledgeCards;
        KnowledgeEvidenceList.ItemsSource = _knowledgeEvidence;
        DirectChatHistoryList.ItemsSource = _directChatHistory;
        DirectChatRefsList.ItemsSource = _directChatRefs;
        // 范围面板使用独立视图：过滤/排序与规范库页互不干扰，但共享同一勾选持久化。
        _scopeView = new ListCollectionView(_standardEntries)
        {
            CustomSort = new StandardEntryComparer(_searchPreferences.SortMode)
        };
        ScopeStandardsList.ItemsSource = _scopeView;
    }

    private string ResolveLibraryPath()
    {
        // A self-contained portable package carries a ready V2 library beside its EXE;
        // the packaged, version-matched library must take precedence over stale user data.
        var portableLibrary = Path.Combine(AppContext.BaseDirectory, "Library");
        if (IsReadyLibrary(portableLibrary)) return portableLibrary;

        // 1.0.1: an installer-recorded active library location wins over the historical
        // default, as long as that library is still ready. A stale/broken record must
        // never block the fallbacks below, so it is ignored and we continue.
        var appDataRoot = Path.GetDirectoryName(_userLibraryPath)!;
        var recorded = ActiveLibraryLocationStore.TryLoad(appDataRoot);
        if (recorded is not null && IsReadyLibrary(recorded.LibraryPath))
            return recorded.LibraryPath;

        if (IsReadyLibrary(_userLibraryPath)) return _userLibraryPath;

        // The production V2 build is intentionally not copied into the test app.
        // This test shell opens the newest ready V2 staging library in place and
        // only uses it for queries, reader navigation and citation verification.
        var stagingLibrary = Directory.EnumerateDirectories(appDataRoot, "Library.v2*.building-*")
            .Where(IsReadyLibrary)
            .OrderByDescending(path => Directory.GetLastWriteTimeUtc(path))
            .FirstOrDefault();
        return stagingLibrary ?? _userLibraryPath;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (IsReadyLibrary(_libraryPath))
        {
            _database = new LibraryDatabase(Path.Combine(_libraryPath, "library.sqlite"), readOnly: true);
            await _database.InitializeAsync();
            _aiEvidenceRetriever = new AiEvidenceRetriever(_database);
        }
        await InitializeReaderAsync();
        await LoadAiSettingsAsync();
        await _workspaceStore.InitializeAsync();
        await LoadWorkspaceAsync();
        await LoadKnowledgeCardsAsync();
        PromptAppendixBox.Text = await _workspaceStore.GetSettingAsync(PromptAppendixSettingKey) ?? string.Empty;
        PromptTemplateBox.Text = await _workspaceStore.GetSettingAsync(PromptTemplateSettingKey)
            ?? AiProtocolClient.DefaultEditablePromptTemplate;
        if (_database is null)
            StatusText.Text = "尚未导入完成的规范库。请选择 CHM 开始本地编译；未完成的旧库不会被查询。";
        else
        {
            await RefreshStatusAsync();
            await LoadStandardsAsync();
            _ = EnsureSemanticIndexAsync();
        }
        // 显示完成后，焦点进入可见的直接聊天输入框；预初始化持久化渲染器，
        // 使首问即可通过 WebMessage 在同一展示面完成流式与最终排版。
        DirectChatBox.Focus();
        _ = InitializeDirectChatRendererAsync();
    }

    private void BrowseWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        NavigationTabs.SelectedIndex = 0;
        SetWorkspace(isAiWorkspace: false);
        SearchBox.Focus();
    }

    private void LibraryWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        NavigationTabs.SelectedIndex = 1;
        SetWorkspace(isAiWorkspace: false);
    }

    private void AiWorkspaceButton_Click(object sender, RoutedEventArgs e)
    {
        SetWorkspace(isAiWorkspace: true);
        DirectChatBox.Focus();
    }

    private void NavigationTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_aiWorkspaceActive)
            SetNavigationButtonStyles(isAiWorkspace: false, libraryActive: NavigationTabs.SelectedIndex == 1);
    }

    private void AiTestQuestionBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // The legacy hidden field remains the single source used by the retrieval
        // and answer pipeline; the visible composer mirrors it for a clear UI.
        if (QuestionBox.Text != AiTestQuestionBox.Text)
            QuestionBox.Text = AiTestQuestionBox.Text;
    }

    private void SubmitAiTestQuestionButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AiTestQuestionBox.Text))
        {
            AiRetrievalStatusText.Text = "请先在上方“测试问题”输入框输入问题。";
            AiTestQuestionBox.Focus();
            return;
        }
        QuestionBox.Text = AiTestQuestionBox.Text.Trim();
        AskButton_Click(AskButton, new RoutedEventArgs(Button.ClickEvent));
    }

    private async void RunDraftPipelineStep_Click(object sender, RoutedEventArgs e)
    {
        if (!TryPreparePipelineQuestion(out var question, out var plan, out var cancellation, out var operationId)) return;
        PipelineStatusText.Text = "第 1 步运行中：仅发送问题与提示词到 AI，不读取本地规范库。";
        _lastPipelineStage = "Draft";
        await GenerateDraftWithoutLibraryAsync(question, plan, GetSelectedAnswerMode(), GetSelectedStandardKeys(), cancellation, operationId);
        if (operationId == _askOperationId && !cancellation.IsCancellationRequested)
            PipelineStatusText.Text = "第 1 步完成：已取得 AI 原始草稿。下一步可单独执行“2. 本地/BGE 取证”。";
    }

    private void RunRetrievePipelineStep_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AiTestQuestionBox.Text))
        {
            PipelineStatusText.Text = "第 2 步未开始：请先在上方输入测试问题。";
            AiTestQuestionBox.Focus();
            return;
        }
        QuestionBox.Text = AiTestQuestionBox.Text.Trim();
        PipelineStatusText.Text = "第 2 步运行中：本地全文/BGE 正在定位候选依据，不会调用 AI。";
        _lastPipelineStage = "Retrieve";
        LocateQuestionEvidenceButton_Click(sender, e);
    }

    private void RunGroundedPipelineStep_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AiTestQuestionBox.Text))
        {
            PipelineStatusText.Text = "第 3 步未开始：请先在上方输入测试问题。";
            AiTestQuestionBox.Focus();
            return;
        }
        QuestionBox.Text = AiTestQuestionBox.Text.Trim();
        var question = WithProjectConditions(QuestionBox.Text);
        if (_preparedAiRetrieval is null || !string.Equals(_preparedAiQuestion, question, StringComparison.Ordinal))
        {
            PipelineStatusText.Text = "第 3 步被拦截：当前问题尚未完成第 2 步取证。请先点击“2. 本地/BGE 取证”。";
            AnswerBox.Text = "流水线测试要求先完成第 2 步。这样能确认 AI 只使用本题、当前范围内的本地候选依据。";
            return;
        }
        PipelineStatusText.Text = $"第 3 步运行中：将第 2 步的 {_preparedAiRetrieval.EvidenceCandidates.Count} 条候选依据提交给 AI。";
        _lastPipelineStage = "Grounded";
        AskButton_Click(AskButton, new RoutedEventArgs(Button.ClickEvent));
    }

    private void RunValidationPipelineStep_Click(object sender, RoutedEventArgs e)
    {
        var pointCount = _answerPoints.Count;
        var matchedPointCount = _answerPoints.Count(point => point.Citations.Count > 0);
        var pendingPointCount = pointCount - matchedPointCount;
        var citationCount = _answerCitations.Count;
        if (_lastPipelineStage != "Grounded")
        {
            PipelineStatusText.Text = "第 4 步未开始：先执行第 3 步，获得带本地依据的 AI 输出。";
            AnswerBox.Text = "第 4 步不调用 AI，只检查第 3 步已经返回的引用、原图/原文跳转和待核对项。";
            return;
        }
        PipelineStatusText.Text = $"第 4 步完成：要点 {pointCount}；已匹配本地依据 {matchedPointCount}；待核对 {pendingPointCount}；可点击引用 {citationCount}。";
        AnswerTitle.Text = "第 4 步 · 本地引用复核结果";
        AnswerBox.Text =
            $"复核对象：第 3 步 AI 输出\n\n" +
            $"可点击本地引用：{citationCount} 条\n" +
            $"回答要点：{pointCount} 个\n" +
            $"已匹配依据的要点：{matchedPointCount} 个\n" +
            $"待人工核对的要点：{pendingPointCount} 个\n\n" +
            "说明：本步不重新请求模型，也不把未匹配内容伪装成已核验。点击下方“引用依据”或“计算书式要点”的链接可检查原文位置。";
    }

    private bool TryPreparePipelineQuestion(
        out string question,
        out EngineeringQuestionPlan plan,
        out CancellationTokenSource cancellation,
        out int operationId)
    {
        question = string.Empty;
        plan = default!;
        cancellation = default!;
        operationId = 0;
        if (string.IsNullOrWhiteSpace(AiTestQuestionBox.Text))
        {
            PipelineStatusText.Text = "测试未开始：请先在上方输入测试问题。";
            AiTestQuestionBox.Focus();
            return false;
        }
        QuestionBox.Text = AiTestQuestionBox.Text.Trim();
        question = WithProjectConditions(QuestionBox.Text);
        plan = EngineeringQuestionPlanner.Build(question);
        _lastEngineeringPlan = plan;
        _askCancellation?.Cancel();
        _askCancellation?.Dispose();
        _askCancellation = new CancellationTokenSource();
        cancellation = _askCancellation;
        operationId = Interlocked.Increment(ref _askOperationId);
        CancelAskButton.IsEnabled = true;
        return true;
    }

    private void LocateAiTestQuestionButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(AiTestQuestionBox.Text))
        {
            AiRetrievalStatusText.Text = "请先在上方“测试问题”输入框输入问题。";
            AiTestQuestionBox.Focus();
            return;
        }
        QuestionBox.Text = AiTestQuestionBox.Text.Trim();
        LocateQuestionEvidenceButton_Click(sender, new RoutedEventArgs(Button.ClickEvent));
    }

    private void SetWorkspace(bool isAiWorkspace)
    {
        _aiWorkspaceActive = isAiWorkspace;
        NavigationPanel.Visibility = isAiWorkspace ? Visibility.Collapsed : Visibility.Visible;
        AiPanel.Visibility = isAiWorkspace ? Visibility.Visible : Visibility.Collapsed;
        NavigationColumn.Width = isAiWorkspace ? new GridLength(0) : new GridLength(310);
        NavigationGapColumn.Width = isAiWorkspace ? new GridLength(0) : new GridLength(10);
        // AI 工作台默认收起原文证据栏：仅在点击可靠引用后展开，不再固定占用 480px。
        ReaderColumn.Width = isAiWorkspace ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ReaderSplitterColumn.Width = new GridLength(0);
        AiColumn.Width = isAiWorkspace ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ReaderSplitter.Visibility = Visibility.Collapsed;
        CloseReaderButton.Visibility = Visibility.Collapsed;
        SetNavigationButtonStyles(isAiWorkspace, !isAiWorkspace && NavigationTabs.SelectedIndex == 1);
        StatusText.Text = isAiWorkspace
            ? "AI 问答：直接提问即可；规范引用完成后变为蓝色可点击链接，点击后右侧展开原文。"
            : "检索与阅读：本地全文检索和 BGE 排序不会调用 AI。";
    }

    private void SetNavigationButtonStyles(bool isAiWorkspace, bool libraryActive)
    {
        var accent = FindResource("AccentBrush") as System.Windows.Media.Brush;
        var white = System.Windows.Media.Brushes.White;
        var black = System.Windows.Media.Brushes.Black;
        AiWorkspaceButton.Background = isAiWorkspace ? accent : white;
        AiWorkspaceButton.Foreground = isAiWorkspace ? white : black;
        BrowseWorkspaceButton.Background = !isAiWorkspace && !libraryActive ? accent : white;
        BrowseWorkspaceButton.Foreground = !isAiWorkspace && !libraryActive ? white : black;
        LibraryWorkspaceButton.Background = !isAiWorkspace && libraryActive ? accent : white;
        LibraryWorkspaceButton.Foreground = !isAiWorkspace && libraryActive ? white : black;
    }

    /// <summary>AI 工作台内展开/收起原文证据栏；用户可拖动分隔条调整宽度。</summary>
    private void SetReaderEvidencePanel(bool open)
    {
        if (!_aiWorkspaceActive) return;
        if (open)
        {
            // 窄窗口时优先保住答案区最小可读宽度：Reader 宽度随可用空间收缩，不被固定 520 挤走答案。
            var available = Math.Max(MinAiAnswerWidth, ActualWidth - MinAiAnswerWidth - 8 - 24);
            ReaderColumn.Width = new GridLength(Math.Min(AiEvidencePanelWidth, Math.Max(280, available)));
            ReaderSplitterColumn.Width = new GridLength(8);
            ReaderSplitter.Visibility = Visibility.Visible;
            CloseReaderButton.Visibility = Visibility.Visible;
            StatusText.Text = "原文证据已打开：点击引用可定位到精确条文；可拖动分隔条调整宽度，或点击“收起原文”。";
        }
        else
        {
            ReaderColumn.Width = new GridLength(0);
            ReaderSplitterColumn.Width = new GridLength(0);
            ReaderSplitter.Visibility = Visibility.Collapsed;
            CloseReaderButton.Visibility = Visibility.Collapsed;
        }
    }

    private void CloseReaderButton_Click(object sender, RoutedEventArgs e) => SetReaderEvidencePanel(open: false);

    private async Task InitializeReaderAsync()
    {
        _readerCacheRoot = ResolveReaderCacheRoot();
        // 正式阅读规范目录：登记 libraryRoot/reader-cache 下已编译好的连续原文，
        // 供标准目录合并与 NavigateToSource 直接定位，不依赖 SQLite 页面记录。
        _readerCatalog = new ReaderCatalog(Path.Combine(_libraryPath, "reader-cache"));
        // WebView2 rejects virtual-host mappings to a non-existent directory.  This
        // happens on a fresh portable installation before the first reader page is
        // generated, and used to leave the reader in a partially initialized state.
        Directory.CreateDirectory(_readerCacheRoot);
        Directory.CreateDirectory(_libraryPath);
        _webViewEnvironment ??= await CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StructSpecAssistant",
                "WebView2"));
        await Reader.EnsureCoreWebView2Async(_webViewEnvironment);
        Reader.CoreWebView2.SetVirtualHostNameToFolderMapping("spec.local", _libraryPath, CoreWebView2HostResourceAccessKind.DenyCors);
        Reader.CoreWebView2.SetVirtualHostNameToFolderMapping("reader.local", _readerCacheRoot, CoreWebView2HostResourceAccessKind.DenyCors);
        Reader.CoreWebView2.WebMessageReceived += Reader_WebMessageReceived;
        Reader.CoreWebView2.NavigationStarting += (_, args) =>
        {
            _readerDocumentReady = false;
            OriginalViewToggleButton.IsEnabled = false;
            if (!args.Uri.StartsWith("https://reader.local/", StringComparison.OrdinalIgnoreCase) &&
                !args.Uri.StartsWith("https://spec.local/", StringComparison.OrdinalIgnoreCase) &&
                !args.Uri.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase))
                args.Cancel = true;
        };
        Reader.NavigationCompleted += (_, args) =>
        {
            _readerDocumentReady = args.IsSuccess &&
                Reader.Source?.Host.Equals("reader.local", StringComparison.OrdinalIgnoreCase) == true;
            OriginalViewToggleButton.IsEnabled = _readerDocumentReady;
        };
        Reader.CoreWebView2.ProcessFailed += (_, args) =>
        {
            _readerDocumentReady = false;
            OriginalViewToggleButton.IsEnabled = false;
            StatusText.Text = "原文渲染组件意外停止，已保留检索结果。请重新打开该规范；若仍发生，请在设置中启用兼容渲染。";
        };
        Reader.CoreWebView2.NavigateToString("<html><body style='font-family:Microsoft YaHei UI,Segoe UI;padding:32px;color:#415466'><h2>整本规范连续阅读</h2><p>从左侧选择规范、章节或检索条文，即可定位到原文并继续上下滚动阅读。</p></body></html>");
    }

    private void Reader_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (Reader.Source?.Host.Equals("reader.local", StringComparison.OrdinalIgnoreCase) != true) return;
        try
        {
            // reader 页面通过 postMessage({ ... }) 发送 JSON 对象：必须以 JSON 方式读取
            // （WebMessageAsJson 属性），仅当消息不是 JSON 时回退字符串 API（SPEC 3.1）。
            var json = TryReadWebMessageJson(e);
            if (json is null) return;
            var message = JsonSerializer.Deserialize<ReaderPositionMessage>(
                json,
                ReaderMessageJsonOptions);
            if (message is null ||
                !string.Equals(message.Type, "reader-position-v1", StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(message.Source)) return;
            SyncReaderNavigation(message);
        }
        catch (JsonException)
        {
            // Ignore malformed content messages; only the generated local reader is trusted.
        }
    }

    /// <summary>
    /// WebView2 WebMessage 读取：JS 侧 postMessage(对象) 自动序列化为 JSON，主机必须用
    /// WebMessageAsJson 属性读取；字符串消息才用 TryGetWebMessageAsString。两者皆不可用时返回 null。
    /// </summary>
    private static string? TryReadWebMessageJson(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try { return e.WebMessageAsJson ?? e.TryGetWebMessageAsString(); }
        catch { return null; }
    }

    private string ResolveReaderCacheRoot()
    {
        var compiled = Path.Combine(_libraryPath, "reader-cache");
        if (Directory.Exists(compiled)) return compiled;
        var libraryId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(_libraryPath))))[..16].ToLowerInvariant();
        var local = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "StructSpecAssistant-Test",
            "ReaderCache",
            libraryId);
        Directory.CreateDirectory(local);
        return local;
    }

    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_libraryPath))
        {
            MessageBox.Show(this,
                "测试版只读连接现有 V2 规范库，禁止导入或改写数据库。请在主线程序执行导入工作。",
                "测试版只读保护",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        var dialog = new OpenFileDialog { Filter = "CHM 帮助文件 (*.chm)|*.chm", Title = "选择本机规范 CHM" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            IsEnabled = false;
            var progress = new Progress<ImportProgress>(item => StatusText.Text = $"{item.Stage}：{item.Current}/{item.Total} {item.Detail}");
            var importer = new ChmImporter();
            var report = await importer.ImportAsync(new ImportOptions(dialog.FileName, _libraryPath, Path.GetFileNameWithoutExtension(dialog.FileName), "本机导入"), progress);
            _database = new LibraryDatabase(Path.Combine(_libraryPath, "library.sqlite"));
            await _database.InitializeAsync();
            _aiEvidenceRetriever = new AiEvidenceRetriever(_database);
            StatusText.Text = "正在按图片内容去重并建立可恢复的本地证据队列…";
            await _database.PrepareEvidenceJobsAsync(_libraryPath);
            await LoadStandardsAsync();
            await RefreshStatusAsync($"导入完成：{report.PagesProcessed} 页、{report.ClausesImported} 条文、{report.TablesImported} 个 HTML 表格、{report.FiguresImported} 张图片/公式；需补规则 {report.PagesNeedingReview}。");
            _ = EnsureSemanticIndexAsync();
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "导入失败", MessageBoxButton.OK, MessageBoxImage.Error);
            await RefreshStatusAsync("导入失败，可重新选择 CHM。");
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        SetWorkspace(isAiWorkspace: false);
        await SearchAsync();
    }

    private async void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) await SearchAsync();
    }

    private async Task SearchAsync()
    {
        if (_database is null) return;
        _searchCancellation?.Cancel();
        _searchCancellation?.Dispose();
        var cancellation = _searchCancellation = new CancellationTokenSource();
        var operationId = Interlocked.Increment(ref _searchOperationId);
        // Snapshot every UI value before entering the worker.  WPF controls have
        // thread affinity; reading SearchBox.Text inside Task.Run was the direct
        // cause of the crash recorded in app-error.log.
        var query = WithProjectConditions(SearchBox.Text);
        var previousQuestion = _lastQuestion;
        var selected = GetSelectedStandardKeys();
        if (_searchPreferences.ManualScope == SearchScopeMode.SelectedStandards && selected.Count == 0)
        {
            StatusText.Text = "当前选择了“只检索已勾选”，但尚未勾选任何规范。请先勾选，或切回检索全部规范。";
            return;
        }
        _answerCitations.Clear();
        StatusText.Text = "正在执行精确、全文和语义混合检索…";
        var scope = _searchPreferences.ManualScope == SearchScopeMode.SelectedStandards ? selected : null;
        // 来源角色开关在查询层生效（SQL 过滤），不允许结果返回后在 C# 侧补滤。
        var roleFilter = new SourceRoleFilter(
            IncludeExplanation: IncludeExplanationCheckBox.IsChecked == true,
            IncludeRevisionHistory: IncludeRevisionHistoryCheckBox.IsChecked == true);
        SearchExperience experience;
        try
        {
            experience = await Task.Run(() => _database.SearchWithExperienceFastAsync(
                query,
                previousQuestion,
                180,
                scope,
                cancellation.Token,
                roleFilter), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (operationId != _searchOperationId || cancellation.IsCancellationRequested) return;
        _lastExperience = experience;
        _lastSearch = _lastExperience.Results;
        var clauses = _lastSearch.Where(item => item.ContentKind == "Clause").Take(50).ToList();
        var related = _lastSearch
            .Where(item => item.ContentKind is "Table" or "Formula" or "Figure")
            .OrderByDescending(item => item.Score)
            .Take(30)
            .ToList();
        _results.Clear();
        foreach (var result in clauses) _results.Add(result);
        _relatedEvidence.Clear();
        foreach (var result in related) _relatedEvidence.Add(result);
        RelatedEvidenceExpander.Header = $"相关数据证据（{related.Count}）";
        RelatedEvidenceExpander.IsExpanded =
            _lastExperience.Understanding.Intent is QueryIntent.NumericValue or QueryIntent.Formula;
        TopicSummaryText.Text = DescribeResultMix(_lastSearch);
        SearchInsightsText.Text = _lastExperience.CoverageNotes.Concat(_lastExperience.ConflictNotes).Any()
            ? string.Join("\n", _lastExperience.CoverageNotes.Concat(_lastExperience.ConflictNotes))
            : "未发现额外的覆盖或版本提示。";
        var scopeLabel = scope is null ? "全部规范" : $"{selected.Count} 本已勾选规范";
        StatusText.Text = clauses.Count == 0
            ? $"在{scopeLabel}中没有检索到条文。可尝试条文号或更短的关键词。"
            : $"在{scopeLabel}中找到 {clauses.Count} 条文，另有 {related.Count} 条表格/公式证据；意图：{DescribeIntent(_lastExperience.Understanding.Intent)}。";
    }

    private void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchResult result) return;
        NavigateToSource(result.SourcePath, result.Anchor);
        _ = PopulateEvidencePreviewAsync(result);
    }

    private void RelatedEvidenceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RelatedEvidenceList.SelectedItem is not SearchResult result) return;
        NavigateToSource(result.SourcePath, result.Anchor);
        _ = PopulateEvidencePreviewAsync(result);
    }

    private void QuestionBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var question = QuestionBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(question))
        {
            QuestionPlanSummaryText.Text = "输入问题后先在本机识别工程对象、设计分支和缺失条件；此阶段不会调用 AI。";
            return;
        }
        var plan = EngineeringQuestionPlanner.Build(WithProjectConditions(question));
        _lastEngineeringPlan = plan;
        var branches = string.Join("、", plan.Branches.Select(item => item.Label).Take(8));
        var missing = plan.MissingInputs.Count == 0
            ? "现有描述已包含主要输入"
            : $"仍需：{string.Join("、", plan.MissingInputs.Take(5))}";
        QuestionPlanSummaryText.Text = $"{plan.Summary}\n设计分支：{branches}\n{missing}";
    }

    private async void LocateQuestionEvidenceButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(QuestionBox.Text))
        {
            AnswerBox.Text = "请先输入需要设计、计算或核查的工程问题。";
            return;
        }
        if (_database is null)
        {
            AnswerBox.Text = "当前未加载完成的规范库，无法执行本地/BGE 定位；但可以使用右侧按钮直接测试 AI 草稿。";
            return;
        }
        var selected = GetSelectedStandardKeys();
        if (_searchPreferences.AiScope == AiSearchScopeMode.SelectedOnly && selected.Count == 0)
        {
            AnswerBox.Text = "当前设置为“只查已勾选规范”，但尚未勾选任何规范。";
            return;
        }
        _askCancellation?.Cancel();
        _askCancellation?.Dispose();
        _askCancellation = new CancellationTokenSource();
        var cancellation = _askCancellation;
        var operationId = Interlocked.Increment(ref _askOperationId);
        _aiWorkItems.Clear();
        _answerCitations.Clear();
        _answerPoints.Clear();
        _answerFormulas.Clear();
        _answerChecklist.Clear();
        _refinementPrompts.Clear();
        var question = WithProjectConditions(QuestionBox.Text);
        var plan = EngineeringQuestionPlanner.Build(question);
        _lastEngineeringPlan = plan;
        _aiWorkItems.Add(new(
            "工程设计框架",
            $"{plan.Summary} 分支：{string.Join(" → ", plan.Branches.Select(item => item.Label))}",
            plan.Branches.Count));
        AnswerBox.Text = "正在使用本地全文检索和 BGE 定位依据；不会调用 AI。";
        AiRetrievalStatusText.Text = "本地定位中：正在按设计分支查找条文、表格和公式。";
        try
        {
            var progress = new Progress<AiRetrievalTrace>(trace =>
            {
                _aiWorkItems.Add(trace);
                ShowLiveEvidenceCandidate(trace);
                AiRetrievalStatusText.Text = $"{trace.Stage}：{trace.Detail}（{trace.EvidenceCount}）";
            });
            var retrieval = await (_aiEvidenceRetriever ??= new AiEvidenceRetriever(_database)).RetrieveAsync(
                question,
                _lastQuestion,
                selected,
                _searchPreferences.AiScope,
                80,
                progress,
                cancellation.Token,
                true);
            if (operationId != _askOperationId || cancellation.IsCancellationRequested) return;
            ApplyAiRetrievalResult(retrieval);
            _preparedAiRetrieval = retrieval;
            _preparedAiQuestion = question;
            _preparedAiScope = selected.ToHashSet(StringComparer.Ordinal);
            _preparedAiScopeMode = _searchPreferences.AiScope;
            _preparedEvidence.Clear();
            foreach (var item in retrieval.EvidenceCandidates.Take(24)) _preparedEvidence.Add(item);
            var clauseCount = retrieval.EvidenceCandidates.Count(item => item.ContentKind == "Clause");
            var structuredCount = retrieval.EvidenceCandidates.Count(item => item.ContentKind is "Table" or "Formula" or "Figure");
            AnswerBox.Text =
                $"本地依据已定位：条文 {clauseCount} 条，表格/公式 {structuredCount} 条。\n\n" +
                $"设计路线：{plan.Summary}\n\n" +
                $"尚未调用 AI。可先核对左侧结果，也可点击“用 AI 生成工程核查报告”。";
            AiRetrievalStatusText.Text = $"本地定位完成：{retrieval.EvidenceCandidates.Count} 条候选依据；未调用 AI。";
            PipelineStatusText.Text = $"第 2 步完成：已定位 {retrieval.EvidenceCandidates.Count} 条候选依据。现在可点击“3. 带依据请 AI”。";
        }
        catch (OperationCanceledException)
        {
            AiRetrievalStatusText.Text = "本地定位已停止。";
            PipelineStatusText.Text = "第 2 步已停止：候选依据未被提交给 AI。";
        }
        catch (Exception exception)
        {
            AnswerBox.Text = $"本地定位未完成：{exception.GetBaseException().Message}";
            AiRetrievalStatusText.Text = "本地定位失败，尚未调用 AI。";
            PipelineStatusText.Text = "第 2 步失败：请查看上方错误后重试；尚未调用 AI。";
        }
    }

    private void ApplyAiRetrievalResult(AiRetrievalResult retrieval)
    {
        _lastExperience = retrieval.Experience;
        _lastSearch = retrieval.EvidenceCandidates;
        _results.Clear();
        foreach (var result in _lastSearch.Where(item => item.ContentKind == "Clause").Take(50)) _results.Add(result);
        _relatedEvidence.Clear();
        foreach (var result in _lastSearch.Where(item => item.ContentKind is "Table" or "Formula" or "Figure").Take(30))
            _relatedEvidence.Add(result);
        RelatedEvidenceExpander.Header = $"相关数据证据（{_relatedEvidence.Count}）";
        RelatedEvidenceExpander.IsExpanded =
            _lastExperience.Understanding.Intent is QueryIntent.NumericValue or QueryIntent.Formula;
        TopicSummaryText.Text = DescribeResultMix(_lastSearch);
    }

    private void PreparedEvidenceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PreparedEvidenceList.SelectedItem is not SearchResult result) return;
        NavigateToSource(result.SourcePath, result.Anchor);
    }

    private void AiLiveEvidenceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AiLiveEvidenceList.SelectedItem is not SearchResult result) return;
        NavigateToSource(result.SourcePath, result.Anchor);
    }

    private void ShowLiveEvidenceCandidate(AiRetrievalTrace trace)
    {
        if (trace.Evidence is not { } evidence) return;
        var target = $"{evidence.ContentKind}:{evidence.Id}:{evidence.SourcePath}:{evidence.Anchor}";
        if (_preparedEvidence.Any(item =>
                $"{item.ContentKind}:{item.Id}:{item.SourcePath}:{item.Anchor}" == target)) return;
        _preparedEvidence.Insert(0, evidence);
        AiLiveEvidenceText.Text = $"\u5b9e\u65f6\u547d\u4e2d\uff1a{evidence.StandardName} {evidence.ClauseNo} \u00b7 {evidence.ContentKind}";
    }

    private async void AskButton_Click(object sender, RoutedEventArgs e)
    {
        // The visible AI composer is authoritative. This assignment also protects
        // against a delayed WPF TextChanged event when the hidden legacy composer
        // is collapsed during a fast click.
        if (!string.IsNullOrWhiteSpace(AiTestQuestionBox.Text))
            QuestionBox.Text = AiTestQuestionBox.Text.Trim();
        _answerCitations.Clear();
        _answerPoints.Clear();
        _answerFormulas.Clear();
        _answerChecklist.Clear();
        _refinementPrompts.Clear();
        _aiWorkItems.Clear();
        _askCancellation?.Cancel();
        _askCancellation?.Dispose();
        _askCancellation = new CancellationTokenSource();
        var cancellation = _askCancellation;
        var operationId = Interlocked.Increment(ref _askOperationId);
        CancelAskButton.IsEnabled = true;
        if (string.IsNullOrWhiteSpace(QuestionBox.Text))
        {
            AnswerBox.Text = "请填写问题。";
            return;
        }
        var questionForEvidence = WithProjectConditions(QuestionBox.Text);
        var designPlan = EngineeringQuestionPlanner.Build(questionForEvidence);
        _lastEngineeringPlan = designPlan;
        _aiWorkItems.Add(new(
            "工程设计框架",
            $"{designPlan.Summary} 分支：{string.Join(" → ", designPlan.Branches.Select(item => item.Label))}",
            designPlan.Branches.Count));
        var answerMode = GetSelectedAnswerMode();
        var selected = GetSelectedStandardKeys();
        if (_database is null)
        {
            await GenerateDraftWithoutLibraryAsync(questionForEvidence, designPlan, answerMode, selected, cancellation, operationId);
            return;
        }
        if (_searchPreferences.AiScope == AiSearchScopeMode.SelectedOnly && selected.Count == 0)
        {
            AnswerBox.Text = "AI 当前设置为“只查已勾选规范”，但尚未勾选任何规范。";
            return;
        }
        var preparedMatchesCurrentQuestion =
            _preparedAiRetrieval is not null &&
            string.Equals(_preparedAiQuestion, questionForEvidence, StringComparison.Ordinal) &&
            _preparedAiScopeMode == _searchPreferences.AiScope &&
            _preparedAiScope is not null &&
            _preparedAiScope.SetEquals(selected);
        if (!preparedMatchesCurrentQuestion)
        {
            AnswerBox.Text = "测试版已把流水线拆开：请先执行“2. 本地/BGE 取证”，再执行“3. 带依据请 AI”。如只想测试模型本身，请执行“1. 直发 AI 草稿”。";
            PipelineStatusText.Text = "第 3 步被拦截：缺少同一问题、同一范围的第 2 步候选依据。";
            CancelAskButton.IsEnabled = false;
            return;
        }
        var retrieval = _preparedAiRetrieval!;
        AskButton.Content = "正在生成核验版…";
        AiRetrievalStatusText.Text = $"第 2 步/5：复用第一步已展示的 {retrieval.EvidenceCandidates.Count} 条本地/BGE 候选依据，准备提交 AI。";
        if (_lastSearch.Count == 0)
        {
            AnswerBox.Text = "本地规范库没有检索到可引用的条文，因此不会请求 AI。";
            return;
        }
        if (string.IsNullOrWhiteSpace(ApiKeyBox.Password) || string.IsNullOrWhiteSpace(QuestionBox.Text))
        {
            AnswerBox.Text = "本地依据已经定位，但尚未配置 API Key。可继续核对本地结果，或在设置中配置 AI 后生成工程核查报告。";
            return;
        }
        var aiElapsed = Stopwatch.StartNew();
        var aiLivePhase = "正在准备可核验回答";
        var receivedCharacters = 0;
        System.Windows.Threading.DispatcherTimer? aiProgressTimer = null;
        System.Windows.Threading.DispatcherTimer? draftRenderTimer = null;
        var draftBuffer = new StringBuilder();
        var draftGate = new object();
        try
        {
            AnswerBox.Text = "正在基于已检索条文生成可核验回答…";
            var protocol = GetSelectedProtocol();
            var profile = new AiProviderProfile("当前配置", protocol, new Uri(EndpointBox.Text.Trim()), ModelBox.Text.Trim(), "memory-only");
            var selection = EvidenceBudgetPlanner.Select(QuestionBox.Text, retrieval.EvidenceCandidates);
            var mode = answerMode;
            var evidenceLimit = designPlan.Specificity == QuestionSpecificity.Broad
                ? 24
                : mode == AiAnswerMode.Quick ? 12 : mode == AiAnswerMode.Checklist ? 20 : 22;
            var evidenceResults = selection.Results
                .Take(evidenceLimit)
                .ToList();
            var evidence = evidenceResults
                .Select(item => new EvidenceSnippet(
                    EvidenceCitationId.Create(item),
                    item.ClauseNo,
                    item.StandardName,
                    item.SourcePath,
                    item.Anchor,
                    CompactEvidence(item.Body, mode == AiAnswerMode.Quick ? 700 : 1000),
                    selected.Count > 0 && !selected.Contains(item.StandardName),
                    item.ContentKind))
                .ToList();
            if (evidence.Count == 0)
            {
                AnswerBox.Text = "当前结果只有目录、前言或其他非精确条文页面，不能作为工程规范依据发送给 AI。";
                return;
            }
            var httpClient = App.SharedHttpClient;
            AiRetrievalStatusText.Text = $"第 3 步/5：已完成证据覆盖，正在发送 {evidence.Count} 条可核验依据。";
            var firstDelta = 0;
            aiLivePhase = $"正在等待 AI 首字节（已发送 {evidence.Count} 条依据）";
            aiProgressTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            aiProgressTimer.Tick += (_, _) =>
            {
                if (operationId != _askOperationId || cancellation.IsCancellationRequested)
                {
                    aiProgressTimer?.Stop();
                    return;
                }
                var elapsed = Math.Max(1, (int)Math.Floor(aiElapsed.Elapsed.TotalSeconds));
                var received = Volatile.Read(ref receivedCharacters);
                AiRetrievalStatusText.Text = received == 0
                    ? $"第 3 步/5：{aiLivePhase} · 已等待 {elapsed} 秒，可随时停止。"
                    : $"第 4 步/5：{aiLivePhase} · 已接收 {received:N0} 个字符 · {elapsed} 秒。";
            };
            aiProgressTimer.Start();
            draftRenderTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(180)
            };
            draftRenderTimer.Tick += (_, _) =>
            {
                if (operationId != _askOperationId || cancellation.IsCancellationRequested)
                {
                    draftRenderTimer?.Stop();
                    return;
                }

                string draft;
                lock (draftGate) draft = draftBuffer.ToString();
                if (!string.IsNullOrWhiteSpace(draft))
                {
                    AnswerBox.Text = BuildStreamingDraftPreview(draft);
                    AiRawOutputBox.Text = draft;
                }
            };
            draftRenderTimer.Start();
            var answerRequest = new GroundedAnswerRequest(
                questionForEvidence,
                evidence,
                mode,
                (_lastExperience?.Understanding.RequiredConditions ?? [])
                    .Concat(designPlan.MissingInputs)
                    .Distinct(StringComparer.Ordinal)
                    .Take(12)
                    .ToList(),
                designPlan,
                PromptAppendix: PromptAppendixBox.Text,
                PromptTemplate: UseEditablePromptTemplateCheckBox.IsChecked == true ? PromptTemplateBox.Text : null);
            AiEffectivePromptBox.Text = AiProtocolClient.RenderInstructionsForDebug(answerRequest);
            AiRawOutputBox.Text = string.Empty;
            GroundedAnswer answer;
            try
            {
                var apiKey = ApiKeyBox.Password;
                answer = await Task.Run(() => new AiProtocolClient(httpClient).AskStreamingAsync(
                    profile,
                    apiKey,
                    answerRequest,
                    delta =>
                    {
                        Interlocked.Add(ref receivedCharacters, delta.Length);
                        lock (draftGate) draftBuffer.Append(delta);
                        if (Interlocked.Exchange(ref firstDelta, 1) != 0) return;
                        Dispatcher.BeginInvoke(() =>
                        {
                            aiLivePhase = "AI 正在输出草稿，随后校验引用、数值和单位";
                            AiRetrievalStatusText.Text = "第 4 步/5：AI 已开始输出；草稿仅用于进度显示，未核验前不会作为正式结论。";
                            AnswerBox.Text = "AI 已开始生成回答，正在持续接收内容…";
                        });
                    },
                    cancellation.Token), cancellation.Token);
            }
            catch (HttpRequestException) when (Volatile.Read(ref receivedCharacters) == 0)
            {
                aiLivePhase = "流式连接未完成，正在使用兼容响应模式";
                AiRetrievalStatusText.Text = "流式连接未完成，正在自动切换为兼容模式…";
                var apiKey = ApiKeyBox.Password;
                answer = await Task.Run(() => new AiProtocolClient(httpClient).AskAsync(
                    profile, apiKey, answerRequest, cancellation.Token), cancellation.Token);
            }
            catch (HttpRequestException) when (Volatile.Read(ref receivedCharacters) > 0)
            {
                string partialDraft;
                lock (draftGate) partialDraft = draftBuffer.ToString();
                AnswerBox.Text = BuildStreamingDraftPreview(partialDraft);
                AiRetrievalStatusText.Text = "AI 流式输出中断：已保留当前草稿。为避免重复等待和计费，本次不会自动重发整题；可稍后重新提交以完成核验。";
                CancelAskButton.IsEnabled = false;
                return;
            }
            draftRenderTimer.Stop();
            AiRawOutputBox.Text = answer.RawModelOutput ?? draftBuffer.ToString();
            _answerFacts.Clear();
            AiRetrievalStatusText.Text = "第 5 步/5：正在核验引用、数值和单位。";
            if (operationId != _askOperationId || cancellation.IsCancellationRequested) return;
            foreach (var fact in answer.Facts ?? []) _answerFacts.Add(fact);
            foreach (var formula in answer.Formulas ?? []) _answerFormulas.Add(formula);
            foreach (var row in answer.Checklist ?? []) _answerChecklist.Add(row);
            foreach (var prompt in answer.RefinementPrompts ?? designPlan.RefinementPrompts)
                _refinementPrompts.Add(prompt);
            var resultsByCitation = evidenceResults.ToDictionary(EvidenceCitationId.Create);
            foreach (var citationId in answer.CitationIds.Distinct(StringComparer.Ordinal))
            {
                if (resultsByCitation.TryGetValue(citationId, out var result))
                    _answerCitations.Add(AnswerCitationCard.From(
                        result,
                        selected.Count > 0 && !selected.Contains(result.StandardName)));
            }
            foreach (var point in answer.Points ?? [])
            {
                var pointCitations = (point.CitationIds ?? [point.CitationId])
                    .Where(resultsByCitation.ContainsKey)
                    .Select(citationId =>
                    {
                        var result = resultsByCitation[citationId];
                        return AnswerCitationCard.From(
                            result,
                            selected.Count > 0 && !selected.Contains(result.StandardName));
                    })
                    .DistinctBy(item => $"{item.SourcePath}#{item.Anchor}")
                    .ToList();
                _answerPoints.Add(new AnswerPointCard(
                    point.Label ?? "规范要点",
                    point.Text,
                    pointCitations.Count == 0 ? "待核对（AI 引用未命中本次检索）" : point.SupportStatus ?? "依据不足",
                    pointCitations));
            }
            var unmatchedCitationCount = answer.UnmatchedCitationIds?.Count ?? 0;
            var evidenceSummary = _answerCitations.Count == 0
                ? "证据不足，AI 未返回可核验引用。"
                : $"本题按“{selection.Scope}”选取 {evidence.Count}/{selection.RequestedCount} 条候选证据；AI 实际引用 {_answerCitations.Count} 条。范围外补充 {retrieval.OutsideSelectedCount} 条候选，均已明确保留规范来源。";
            if (unmatchedCitationCount > 0)
                evidenceSummary += $"\nAI 另有 {unmatchedCitationCount} 条引用未命中本次检索：答案已展示为草稿，相关要点标记为“待核对”，不会提供错误跳转。";
            var missingInputs = (answer.MissingInputs ?? designPlan.MissingInputs).Count == 0
                ? "现有描述已包含主要输入。"
                : string.Join("、", answer.MissingInputs ?? designPlan.MissingInputs);
            AnswerTitle.Text = answer.Title ?? $"{designPlan.Subject}工程核查报告";
            AnswerBox.Text =
                $"{answer.Conclusion}\n\n" +
                $"适用条件：{answer.Conditions ?? "按各要点所列条件使用"}\n\n" +
                $"尚缺输入：{missingInputs}\n\n" +
                $"风险提示：{answer.Risks ?? "未特别说明"}\n\n" +
                evidenceSummary;
            if (ShowRawAiOutputCheckBox.IsChecked == true)
            {
                AnswerTitle.Text = "AI 原始输出（测试模式）";
                AnswerBox.Text = answer.RawModelOutput ?? draftBuffer.ToString();
            }
            _lastQuestion = QuestionBox.Text.Trim();
            var history = new WorkspaceHistory(_lastQuestion, _lastExperience?.Understanding.Intent.ToString() ?? "General", answer.Conclusion, DateTimeOffset.UtcNow);
            _history.Insert(0, history);
            _ = PersistHistoryAsync(history);
            SearchInsightsText.Text = string.Join("\n", (_lastExperience?.CoverageNotes ?? []).Concat(_lastExperience?.ConflictNotes ?? []));
            AiRetrievalStatusText.Text = unmatchedCitationCount == 0
                ? $"完成：已生成 {_answerPoints.Count} 个可点击要点，引用 {_answerCitations.Count} 条本地规范依据。"
                : $"已展示 AI 草稿：{_answerPoints.Count} 个要点，其中 {unmatchedCitationCount} 条引用待核对；已匹配依据仍可点击。";
            _lastPipelineStage = "Grounded";
            PipelineStatusText.Text = $"第 3 步完成：AI 已返回；可点击引用 {_answerCitations.Count} 条。现在可点击“4. 复核当前输出”，该步不会再调用 AI。";
            CancelAskButton.IsEnabled = false;
        }
        catch (OperationCanceledException)
        {
            AnswerBox.Text = "已停止本次回答；已检索到的本地结果仍保留，可修改问题后重新提问。";
            AiRetrievalStatusText.Text = "本次回答已停止。";
            CancelAskButton.IsEnabled = false;
        }
        catch (Exception exception)
        {
            _answerCitations.Clear();
            _answerPoints.Clear();
            AnswerBox.Text = $"AI 请求未完成：{exception.GetBaseException().Message}";
            CancelAskButton.IsEnabled = false;
        }
        finally
        {
            aiProgressTimer?.Stop();
            draftRenderTimer?.Stop();
            if (operationId == _askOperationId) AskButton.Content = "重新生成 AI 核验报告";
        }
    }

    private async Task GenerateDraftWithoutLibraryAsync(
        string question,
        EngineeringQuestionPlan designPlan,
        AiAnswerMode mode,
        IReadOnlyCollection<string> selectedStandards,
        CancellationTokenSource cancellation,
        int operationId)
    {
        if (string.IsNullOrWhiteSpace(ApiKeyBox.Password))
        {
            AnswerBox.Text = "未加载规范库；可以测试 AI 草稿，但请先在“AI 连接设置”填写 API Key。";
            AiRetrievalStatusText.Text = "未加载本地规范库：本次不能做规范核验。";
            CancelAskButton.IsEnabled = false;
            return;
        }

        try
        {
            AskButton.Content = "AI 草稿生成中…";
            AnswerTitle.Text = "AI 原始输出（无规范库测试）";
            AnswerBox.Text = "正在把问题直接发送给 AI；本次不检索、不核验规范。";
            var request = new GroundedAnswerRequest(
                question, [], mode, designPlan.MissingInputs, designPlan,
                AiAnswerStage.Draft, selectedStandards.ToList(),
                PromptAppendixBox.Text,
                UseEditablePromptTemplateCheckBox.IsChecked == true ? PromptTemplateBox.Text : null);
            AiEffectivePromptBox.Text = AiProtocolClient.RenderInstructionsForDebug(request);
            AiRawOutputBox.Text = string.Empty;
            var output = new StringBuilder();
            var outputGate = new object();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            timer.Tick += (_, _) =>
            {
                if (operationId != _askOperationId || cancellation.IsCancellationRequested)
                {
                    timer.Stop();
                    return;
                }
                string raw;
                lock (outputGate) raw = output.ToString();
                if (string.IsNullOrWhiteSpace(raw)) return;
                AiRawOutputBox.Text = raw;
                AnswerBox.Text = raw;
            };
            timer.Start();
            var profile = new AiProviderProfile("当前配置", GetSelectedProtocol(), new Uri(EndpointBox.Text.Trim()), ModelBox.Text.Trim(), "memory-only");
            var answer = await Task.Run(() => new AiProtocolClient(App.SharedHttpClient).AskStreamingAsync(
                profile, ApiKeyBox.Password, request,
                delta => { lock (outputGate) output.Append(delta); },
                cancellation.Token), cancellation.Token);
            timer.Stop();
            if (operationId != _askOperationId || cancellation.IsCancellationRequested) return;
            var rawOutput = answer.RawModelOutput ?? output.ToString();
            AiRawOutputBox.Text = rawOutput;
            AnswerBox.Text = ShowRawAiOutputCheckBox.IsChecked == true
                ? rawOutput
                : answer.Conclusion;
            AiRetrievalStatusText.Text = "AI 草稿已生成；当前未加载规范库，因此未进行本地检索和引用核验。";
        }
        catch (OperationCanceledException)
        {
            AiRetrievalStatusText.Text = "已停止 AI 草稿测试。";
        }
        catch (Exception exception)
        {
            AnswerBox.Text = $"AI 草稿测试失败：{exception.GetBaseException().Message}";
            AiRetrievalStatusText.Text = "请求未完成；请查看下方完整提示词和模型原始输出。";
        }
        finally
        {
            if (operationId == _askOperationId)
            {
                CancelAskButton.IsEnabled = false;
                AskButton.Content = "发送测试问题给 AI";
            }
        }
    }

    private async Task GenerateDraftAndLocateAsync(
        string question,
        EngineeringQuestionPlan designPlan,
        AiAnswerMode mode,
        HashSet<string> selected,
        CancellationTokenSource cancellation,
        long operationId)
    {
        if (_database is null) return;

        var endpoint = new Uri(EndpointBox.Text.Trim());
        var profile = new AiProviderProfile("当前配置", GetSelectedProtocol(), endpoint, ModelBox.Text.Trim(), "memory-only");
        var apiKey = ApiKeyBox.Password;
        var allowedStandards = selected.OrderBy(item => item, StringComparer.Ordinal).ToList();
        var progress = new Progress<AiRetrievalTrace>(trace =>
        {
            if (operationId != _askOperationId || cancellation.IsCancellationRequested) return;
            _aiWorkItems.Add(trace);
            ShowLiveEvidenceCandidate(trace);
        });
        var retrievalTask = (_aiEvidenceRetriever ??= new AiEvidenceRetriever(_database)).RetrieveAsync(
            question,
            _lastQuestion,
            selected,
            _searchPreferences.AiScope,
            120,
            progress,
            cancellation.Token,
            true);

        var receivedCharacters = 0;
        var firstDelta = 0;
        var buffer = new StringBuilder();
        var bufferGate = new object();
        var elapsed = Stopwatch.StartNew();
        var renderTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        renderTimer.Tick += (_, _) =>
        {
            if (operationId != _askOperationId || cancellation.IsCancellationRequested)
            {
                renderTimer.Stop();
                return;
            }
            string partial;
            lock (bufferGate) partial = buffer.ToString();
            if (!string.IsNullOrWhiteSpace(partial))
            {
                AnswerBox.Text = BuildStreamingDraftPreview(partial);
                AiRawOutputBox.Text = partial;
            }
            AiRetrievalStatusText.Text = $"AI \u8349\u7a3f\u6b63\u5728\u8f93\u51fa\uff08\u5df2\u63a5\u6536 {Volatile.Read(ref receivedCharacters):N0} \u5b57\uff09\uff1b\u89c4\u8303\u53cd\u67e5\u540c\u65f6\u8fdb\u884c\u4e2d\u3002";
        };

        try
        {
            AnswerTitle.Text = $"{designPlan.Subject} \u00b7 AI \u5de5\u7a0b\u601d\u8def\uff08\u5f85\u6838\u9a8c\uff09";
            AnswerBox.Text = "AI \u6b63\u5728\u5f62\u6210\u5de5\u7a0b\u5224\u5b9a\u6846\u67b6\uff1b\u672c\u5730\u89c4\u8303\u53cd\u67e5\u5df2\u5728\u540e\u53f0\u540c\u65f6\u542f\u52a8\u3002";
            AiRetrievalStatusText.Text = "AI \u8349\u7a3f\u4e0e\u89c4\u8303\u53cd\u67e5\u5e76\u884c\u542f\u52a8\uff1b\u4e0d\u7b49\u5f85 BGE \u5b9a\u4f4d\u3002";
            renderTimer.Start();
            var request = new GroundedAnswerRequest(
                question,
                [],
                mode,
                designPlan.MissingInputs,
                designPlan,
                AiAnswerStage.Draft,
                allowedStandards,
                PromptAppendixBox.Text,
                UseEditablePromptTemplateCheckBox.IsChecked == true ? PromptTemplateBox.Text : null);
            AiEffectivePromptBox.Text = AiProtocolClient.RenderInstructionsForDebug(request);
            AiRawOutputBox.Text = string.Empty;
            var answer = await Task.Run(() => new AiProtocolClient(App.SharedHttpClient).AskStreamingAsync(
                profile,
                apiKey,
                request,
                delta =>
                {
                    Interlocked.Add(ref receivedCharacters, delta.Length);
                    lock (bufferGate) buffer.Append(delta);
                    if (Interlocked.Exchange(ref firstDelta, 1) == 0)
                        Dispatcher.BeginInvoke(new Action(() =>
                        {
                            AiRetrievalStatusText.Text = "AI \u5df2\u5f00\u59cb\u8f93\u51fa\u5de5\u7a0b\u8349\u7a3f\uff1b\u89c4\u8303\u53cd\u67e5\u7ee7\u7eed\u5728\u540e\u53f0\u8fd0\u884c\u3002";
                        }));
                },
                cancellation.Token), cancellation.Token);
            renderTimer.Stop();
            if (operationId != _askOperationId || cancellation.IsCancellationRequested) return;

            _answerPoints.Clear();
            _answerCitations.Clear();
            _answerFormulas.Clear();
            _answerChecklist.Clear();
            foreach (var point in answer.Points ?? [])
                _answerPoints.Add(new AnswerPointCard(point.Label ?? "AI \u8349\u7a3f\u8981\u70b9", point.Text, "\u5f85\u6838\u5bf9", []));
            AnswerTitle.Text = answer.Title ?? $"{designPlan.Subject} \u00b7 AI \u5de5\u7a0b\u8349\u7a3f";
            AnswerBox.Text = $"{answer.Conclusion}\n\n\u9002\u7528\u8fb9\u754c\uff1a{answer.Conditions ?? "\u9879\u76ee\u53c2\u6570\u548c\u89c4\u8303\u539f\u6587\u4ecd\u5728\u6838\u5bf9\u3002"}\n\n\u72b6\u6001\uff1a\u4ee5\u4e0b\u5185\u5bb9\u662f AI \u5de5\u7a0b\u8349\u7a3f\uff1b\u6761\u53f7\u3001\u6570\u503c\u548c\u6784\u9020\u7ed3\u8bba\u987b\u5f85\u672c\u5730\u89c4\u8303\u53cd\u67e5\u547d\u4e2d\u540e\u624d\u53ef\u4f5c\u4e3a\u6b63\u5f0f\u4f9d\u636e\u3002";
            if (ShowRawAiOutputCheckBox.IsChecked == true)
            {
                AnswerTitle.Text = "AI \u539f\u59cb\u8f93\u51fa\uff08\u6d4b\u8bd5\u6a21\u5f0f\uff09";
                AnswerBox.Text = answer.RawModelOutput ?? buffer.ToString();
            }
            AiRetrievalStatusText.Text = $"AI \u8349\u7a3f\u5df2\u663e\u793a\uff08{elapsed.Elapsed.TotalSeconds:F1} \u79d2\uff09\uff1b\u6b63\u5728\u5b8c\u6210\u5df2\u52fe\u9009\u89c4\u8303\u5185\u7684\u53cd\u67e5\u3002";

            var retrieval = await retrievalTask;
            if (operationId != _askOperationId || cancellation.IsCancellationRequested) return;
            ApplyAiRetrievalResult(retrieval);
            _preparedAiRetrieval = retrieval;
            _preparedAiQuestion = question;
            _preparedAiScope = selected.ToHashSet(StringComparer.Ordinal);
            _preparedAiScopeMode = _searchPreferences.AiScope;
            _preparedEvidence.Clear();
            foreach (var item in retrieval.EvidenceCandidates.Take(32)) _preparedEvidence.Add(item);
            if (retrieval.EvidenceCandidates.Count == 0)
            {
                AiRetrievalStatusText.Text = "AI \u5de5\u7a0b\u601d\u8def\u5df2\u663e\u793a\uff1b\u4f46\u52fe\u9009\u89c4\u8303\u4e2d\u672a\u5b9a\u4f4d\u5230\u53ef\u7528\u4f9d\u636e\uff0c\u4e0d\u4f1a\u5192\u5145\u4e3a\u6838\u9a8c\u7ed3\u8bba\u3002";
                AskButton.Content = "重新生成 AI 工程思路";
                return;
            }

            AiRetrievalStatusText.Text = $"\u5df2\u5b9a\u4f4d {retrieval.EvidenceCandidates.Count} \u6761\u5019\u9009\u4f9d\u636e\uff1b\u6b63\u5728\u81ea\u52a8\u751f\u6210\u5e26\u6761\u6587/\u8868\u683c\u5f15\u7528\u7684\u6838\u9a8c\u7248\u3002";
            AskButton.Content = "正在生成核验版…";
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (operationId != _askOperationId || cancellation.IsCancellationRequested) return;
                AskButton_Click(AskButton, new RoutedEventArgs(Button.ClickEvent));
            }));
        }
        catch (OperationCanceledException)
        {
            AiRetrievalStatusText.Text = "AI \u8349\u7a3f\u6216\u540e\u53f0\u53cd\u67e5\u5df2\u505c\u6b62\u3002";
        }
        catch (Exception exception)
        {
            AnswerBox.Text = $"AI \u8349\u7a3f\u672a\u5b8c\u6210\uff1a{exception.GetBaseException().Message}";
            AiRetrievalStatusText.Text = "AI \u8349\u7a3f\u672a\u5b8c\u6210\uff1b\u672c\u5730\u89c4\u8303\u667a\u80fd\u5b9a\u4f4d\u4ecd\u53ef\u5355\u72ec\u4f7f\u7528\u3002";
        }
        finally
        {
            renderTimer.Stop();
            if (operationId == _askOperationId)
            {
                CancelAskButton.IsEnabled = false;
                if (_preparedAiRetrieval is null) AskButton.Content = "重新生成 AI 工程思路";
            }
        }
    }

    private Task EnsureSemanticIndexAsync()
    {
        // Building a full BGE index is a library-build operation, not a UI startup
        // task. FTS remains available immediately until a packaged matching index exists.
        return Task.CompletedTask;
    }

    private async Task BuildSemanticIndexAsync()
    {
        var databasePath = Path.Combine(_libraryPath, "library.sqlite");
        var modelDirectory = SemanticModelLocator.Find();
        if (_database is null || modelDirectory is null ||
            await SemanticIndexBuilder.IsReadyAsync(databasePath)) return;
        try
        {
            var progress = new Progress<SemanticIndexProgress>(item =>
                StatusText.Text = $"本地语义索引 {item.Stage}：{item.Current}/{item.Total}；{item.Detail}");
            await Task.Run(() => new SemanticIndexBuilder(databasePath, modelDirectory).BuildAsync(progress));
            await RefreshStatusAsync("本地语义索引已就绪；后续启动无需重建。");
        }
        catch (Exception exception)
        {
            await RefreshStatusAsync($"语义索引暂未完成：{exception.Message}；精确和全文检索仍可用。");
        }
    }

    private void CitationNavigateButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AnswerCitationCard citation })
            NavigateToSource(citation.SourcePath, citation.Anchor);
    }

    private void CancelAskButton_Click(object sender, RoutedEventArgs e)
    {
        _askCancellation?.Cancel();
        CancelAskButton.IsEnabled = false;
        AiRetrievalStatusText.Text = "正在停止当前回答…";
    }

    private void DirectChatBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) != ModifierKeys.Shift)
        {
            e.Handled = true;
            _ = SendDirectChatAsync();
        }
    }

    private async void SendDirectChatButton_Click(object sender, RoutedEventArgs e) => await SendDirectChatAsync();

    private async Task SendDirectChatAsync()
    {
        var question = DirectChatBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(question))
        {
            DirectChatStatusText.Text = "请先在直接聊天输入框输入问题。";
            DirectChatBox.Focus();
            return;
        }
        _directChatCancellation?.Cancel();
        _directChatCancellation?.Dispose();
        _directChatCancellation = new CancellationTokenSource();
        var cancellation = _directChatCancellation;
        var operationId = Interlocked.Increment(ref _directChatOperationId);
        // 新一轮开始：重置渲染降级与完成回执状态，避免上一轮残留覆盖本轮。
        _directChatStreamRaw = string.Empty;
        _directChatStreamFallbackShown = false;
        _pendingDirectChatCompletion = null;
        DirectChatStatusText.Text = "正在生成工程答复…";
        // 确保持久化渲染器已初始化（幂等）：ready 前的消息会进入积压队列。
        await InitializeDirectChatRendererAsync();
        SetDirectChatPlainText(string.Empty);
        ResetDirectChatRendererAsync(operationId);
        DirectChatRefsList.ItemsSource = null;
        _directChatRefs.Clear();
        DirectChatRefsList.ItemsSource = _directChatRefs;

        var selected = GetSelectedStandardKeys();
        if (selected.Count == 0)
        {
            // SPEC 1.4：发送前必须读取当前已选规范作为范围；没有已选规范时给出可操作提示且不发送请求。
            DirectChatStatusText.Text = "尚未选择任何规范：请先点击上方“回答范围”选择常用规范或逐本勾选，AI 才会基于所选规范回答。";
            ScopePanelToggle.IsChecked = true;
            DirectChatBox.Focus();
            return;
        }
        if (string.IsNullOrWhiteSpace(ApiKeyBox.Password))
        {
            DirectChatStatusText.Text = "尚未配置 API Key，无法发送直接聊天；本地检索/阅读仍可用。";
            return;
        }

        try
        {
            var configuredModel = ModelBox.Text.Trim();
            var directChatModel = ResolveFastDirectChatModel(configuredModel);
            var profile = new AiProviderProfile("直接聊天", GetSelectedProtocol(), new Uri(EndpointBox.Text.Trim()), directChatModel, "memory-only");
            var allowedStandards = selected.OrderBy(item => item, StringComparer.Ordinal).ToList();
            // 日常直接聊天走轻量提示词（可读文本，不强制 JSON/checklist/formulas），
            // 不复用深度核查的高负担模板；深度核查流水线(1→2→3→4)仍走 AskAsync。
            var request = new GroundedAnswerRequest(
                WithProjectConditions(BuildDirectChatQuestion(question)),
                [],
                AiAnswerMode.Quick,
                [],
                null,
                AiAnswerStage.Draft,
                allowedStandards,
                PromptAppendixBox.Text,
                LightweightDirectChat: true);
            AiEffectivePromptBox.Text = AiProtocolClient.RenderInstructionsForDebug(request);

            var output = new StringBuilder();
            var outputGate = new object();
            var receivedChars = 0;
            var reasoningOutput = new StringBuilder();
            long firstByteAtMs = -1;
            var stopwatch = Stopwatch.StartNew();
            var streamCapable = AiProtocolClient.SupportsStreaming(profile.Protocol);
            DirectChatStatusText.Text = streamCapable
                ? directChatModel == configuredModel
                    ? "正在连接（等待 AI 首字节）…"
                    : $"直接聊天已切换为快速模型 {directChatModel}，正在等待 AI 首字节…"
                : "当前协议不支持流式：正在等待完整响应，请稍候（可随时取消）。";
            DirectChatAnalysisExpander.Visibility = Visibility.Visible;
            DirectChatAnalysisExpander.IsExpanded = true;
            DirectChatAnalysisPreviewBox.Text = "• 已收到问题，正在识别工程对象和适用条件…";
            const long firstByteThresholdMs = 15000;
            // 统一按批节流（100ms）：阶段状态与流式内容快照都投递到同一持久渲染器，
            // 绝不逐字符触发整页重载。
            _directChatStreamTimer?.Stop();
            _directChatStreamTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _directChatStreamTimer.Tick += (_, _) =>
            {
                if (operationId != _directChatOperationId || cancellation.IsCancellationRequested)
                {
                    _directChatStreamTimer?.Stop();
                    return;
                }
                string raw;
                int chars;
                string reasoning;
                lock (outputGate) { raw = output.ToString(); chars = receivedChars; reasoning = reasoningOutput.ToString(); }
                var firstAt = Interlocked.Read(ref firstByteAtMs);
                if (firstAt < 0)
                {
                    var waitedMs = stopwatch.ElapsedMilliseconds;
                    var waitingText = waitedMs > firstByteThresholdMs
                        ? $"仍在等待首字节（已等待 {waitedMs / 1000} 秒）：可能流式不可用，正在等待完整响应，可随时取消。"
                        : $"正在连接（等待 AI 首字节，已 {waitedMs / 1000} 秒）…";
                    DirectChatStatusText.Text = waitingText;
                    SetDirectChatStage(waitingText, operationId);
                }
                else if (!string.IsNullOrWhiteSpace(raw))
                {
                    var receivingText = $"已接收首字节，正在流式输出…（已接收 {chars} 个字符）";
                    DirectChatStatusText.Text = receivingText;
                    SetDirectChatStage(receivingText, operationId);
                }
                // 正文尚未到达时，用供应商明确返回的真实 reasoning 增量更新分析面板。
                // 同样按批节流，避免逐 token 冲刷 Dispatcher；正文首 token 到达
                // 后由该回调负责清空并折叠，此处在正文出现后不再写入 reasoning。
                if (firstAt < 0 && !string.IsNullOrWhiteSpace(reasoning))
                    DirectChatAnalysisPreviewBox.Text = reasoning;
                // 流式快照：走与最终排版完全相同的渲染管线（100ms 一批）。
                if (!string.IsNullOrWhiteSpace(raw))
                    FlushDirectChatStreaming(operationId, raw);
            };
            _directChatStreamTimer.Start();
            GroundedAnswer answer;
            try
            {
                answer = await Task.Run(() => new AiProtocolClient(App.SharedHttpClient).AskLightweightAsync(
                    profile,
                    ApiKeyBox.Password,
                    request,
                    delta =>
                    {
                        lock (outputGate)
                        {
                            output.Append(delta);
                            receivedChars += delta.Length;
                        }
                        var previous = Interlocked.CompareExchange(ref firstByteAtMs, Environment.TickCount64, -1);
                        if (previous < 0)
                        {
                            Dispatcher.BeginInvoke(() =>
                            {
                                if (operationId != _directChatOperationId) return;
                                DirectChatAnalysisPreviewBox.Clear();
                                DirectChatAnalysisExpander.IsExpanded = false;
                            });
                        }
                    },
                    cancellation.Token,
                    onReasoningContent: delta =>
                    {
                        lock (outputGate)
                        {
                            reasoningOutput.Append(delta);
                        }
                    }), cancellation.Token);
            }
            catch (HttpRequestException) when (output.Length == 0)
            {
                // 流式连接/首字节失败 → 降级为非流式完整响应，不再空等。
                DirectChatStatusText.Text = "流式连接未完成：正在等待完整响应，请稍候（可随时取消）。";
                answer = await Task.Run(() => new AiProtocolClient(App.SharedHttpClient).AskLightweightAsync(
                    profile, ApiKeyBox.Password, request, null, cancellation.Token, forceNonStreaming: true), cancellation.Token);
            }
            _directChatStreamTimer?.Stop();
            stopwatch.Stop();
            DirectChatAnalysisPreviewBox.Clear();
            DirectChatAnalysisExpander.IsExpanded = false;
            if (operationId != _directChatOperationId || cancellation.IsCancellationRequested) return;
            var rawOutput = answer.RawModelOutput ?? output.ToString();
            var displayOutput = BuildDirectChatDisplay(answer, rawOutput);
            SetDirectChatStage("正在整理引用…", operationId);

            // 后台解析引用并映射到本地库，产出三态。
            if (_database is not null)
            {
                var resolver = new CitationResolver(_database);
                var result = await resolver.ResolveTextAsync(rawOutput, selected, cancellation.Token);
                _directChatRefs.Clear();
                foreach (var resolution in result.Resolutions)
                    _directChatRefs.Add(DirectChatRefCard.From(resolution));
                // 先以精确/待核实状态渲染最终答案。
                await ShowDirectChatFinalAnswerAsync(displayOutput, result.Resolutions, operationId);

                // 有界反向查找：对仍未定位的稳定引用产“可能对应，请核对”候选（绝不升级为已定位），
                // 反查完成后用带候选的解析结果重渲染，并尊重取消与当前操作身份。
                var hasUnresolved = result.Resolutions.Any(resolution => resolution.State == CitationState.Pending);
                if (hasUnresolved)
                {
                    DirectChatStatusText.Text = "正在反查引用…";
                    var repair = new CitationRepairService(_database);
                    var repaired = await repair.RepairAsync(result.Resolutions, rawOutput, selected, cancellation.Token);
                    if (operationId != _directChatOperationId || cancellation.IsCancellationRequested) return;
                    _directChatRefs.Clear();
                    foreach (var resolution in repaired)
                        _directChatRefs.Add(DirectChatRefCard.From(resolution));
                    await ShowDirectChatFinalAnswerAsync(displayOutput, repaired, operationId);
                }
            }
            else await ShowDirectChatFinalAnswerAsync(displayOutput, [], operationId);

            AddDirectChatHistory(question, displayOutput);
            var refSummary = _directChatRefs.Count == 0
                ? "未从该答复中解析出可定位的规范引用；答复可能是通用判断，或引用需人工核实。"
                : $"已解析 {_directChatRefs.Count} 条引用：{string.Join("、", _directChatRefs.Select(item => item.StateLabel))}。";
            // SPEC 3.5：完成状态只在呈现端确认收到并显示富文本（rendered 回执）后才写入，
            // 不以“宿主已投递”误判为用户已看到答案；回执到达后由 DirectChatView_WebMessageReceived 显示。
            _pendingDirectChatCompletion =
                $"直接聊天完成（耗时 {stopwatch.Elapsed.TotalSeconds:0.0} 秒）：{refSummary} 可点击“定位到规范原文”核验。";
            // 完成后页面内阶段状态自动隐藏，不长时间占据答案空间。
            SetDirectChatStage(string.Empty, operationId);
        }
        catch (OperationCanceledException)
        {
            DirectChatStatusText.Text = "已停止本次直接聊天；已接收内容保留，可修改问题后重新提问。";
        }
        catch (Exception exception)
        {
            DirectChatStatusText.Text = $"直接聊天未完成：{exception.GetBaseException().Message}";
        }
    }

    private void ClearDirectChatButton_Click(object sender, RoutedEventArgs e)
    {
        _directChatCancellation?.Cancel();
        _directChatHistory.Clear();
        _directChatRefs.Clear();
        SetDirectChatPlainText(string.Empty);
        ResetDirectChatRendererAsync(_directChatOperationId);
        DirectChatStatusText.Text = "已清空直接聊天会话与引用。";
    }

    private void DirectChatNavigateButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: DirectChatRefCard refCard }) return;
        if (!refCard.Navigable)
        {
            DirectChatStatusText.Text = $"“{refCard.DisplayText}”尚未精确定位，不能伪造跳转；请查看候选或继续追问。";
            return;
        }
        NavigateToSource(refCard.SourcePath, refCard.Anchor);
    }

    private string BuildDirectChatQuestion(string question)
    {
        if (_directChatHistory.Count == 0) return question;
        var history = string.Join("\n", _directChatHistory.TakeLast(MaxDirectChatHistoryTurns * 2));
        if (history.Length > 1600) history = history[^1600..];
        return $"当前用户问题：{question}\n\n以下为同一会话的精简上下文，只用于理解追问；不要把其中未定位的规范引用当作已核验：\n{history}";
    }

    private static string ResolveFastDirectChatModel(string configuredModel) =>
        string.Equals(configuredModel, "deepseek-reasoner", StringComparison.OrdinalIgnoreCase)
            ? "deepseek-chat"
            : configuredModel;

    private static string BuildDirectChatDisplay(GroundedAnswer answer, string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(answer.Conclusion)) return rawOutput;
        // Lightweight everyday chat returns readable text directly (no structured
        // JSON), so show it as-is rather than wrapping it in an empty report skeleton.
        if ((answer.Sections is null || answer.Sections.Count == 0) &&
            (answer.Points is null || answer.Points.Count == 0))
            return answer.Conclusion;
        var output = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(answer.Title)) output.AppendLine(answer.Title).AppendLine();
        output.AppendLine("结论").AppendLine(answer.Conclusion);
        foreach (var section in answer.Sections ?? [])
        {
            output.AppendLine().AppendLine(section.Title);
            foreach (var point in section.Points)
                output.AppendLine($"• {point.Text}");
        }
        if (!string.IsNullOrWhiteSpace(answer.Conditions)) output.AppendLine().AppendLine("适用条件").AppendLine(answer.Conditions);
        if (!string.IsNullOrWhiteSpace(answer.Risks)) output.AppendLine().AppendLine("风险与例外").AppendLine(answer.Risks);
        if ((answer.MissingInputs?.Count ?? 0) > 0)
            output.AppendLine().AppendLine("仍需确认").AppendLine(string.Join("、", answer.MissingInputs!));
        return output.ToString().Trim();
    }

    private void SetDirectChatPlainText(string text)
    {
        DirectChatAnswerBox.Document = new FlowDocument(new Paragraph(new Run(text)))
        {
            PagePadding = new Thickness(0)
        };
    }

    /// <summary>新问题/清空时重置持久化渲染器展示面（清空正文、隐藏阶段状态）。</summary>
    private void ResetDirectChatRendererAsync(int operationId)
    {
        _directChatStreamTimer?.Stop();
        _lastSentStreamHtml = string.Empty;
        var payload = new { type = "clear", answerId = operationId };
        SendDirectChatRendererAsync(JsonSerializer.Serialize(payload));
    }

    /// <summary>完整答案到达并完成引用解析后，通过 WebMessage 在同一持久展示面注入最终排版。</summary>
    private async Task ShowDirectChatFinalAnswerAsync(
        string text,
        IReadOnlyList<CitationResolution> resolutions,
        int operationId)
    {
        _lastDirectChatRender = (text, resolutions);
        _directChatResolutions = resolutions;
        try
        {
            var html = DirectChatHtmlRenderer.RenderBody(text, resolutions);
            await InitializeDirectChatRendererAsync();
            var version = Interlocked.Increment(ref _directChatRenderVersion);
            var payload = new
            {
                type = "render",
                answerId = operationId,
                version,
                html
            };
            SendDirectChatRendererAsync(JsonSerializer.Serialize(payload));
            HideRenderFallback();
            RecordRenderDiagnostic(
                $"render answerId={operationId} version={version} len={text.Length} " +
                $"tables={CountTableRows(text)} formulas={CountLatexSpans(text)} refs={resolutions.Count} ok");
        }
        catch (Exception exception)
        {
            RecordRenderDiagnostic($"render-failed answerId={operationId} message={TruncateDiagnostic(exception.GetBaseException().Message)} restored=fallback");
            ShowRenderFallback(text);
        }
    }

    /// <summary>
    /// 初始化固定本地渲染文档（https://renderer.local/direct-chat.html），只导航一次；
    /// 之后流式与最终排版全部通过 WebMessage/DOM 更新，不再有逐次 NavigateToString 的
    /// 答案渲染生命周期。ready 握手前发送的消息进入积压队列，ready 后按序补发。
    /// </summary>
    private async Task InitializeDirectChatRendererAsync()
    {
        if (_directChatRendererInitialized) return;
        // 复用现有 CoreWebView2Environment（同一用户数据目录/浏览器进程），避免重复进程。
        _webViewEnvironment ??= await CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StructSpecAssistant",
                "WebView2"));
        await DirectChatView.EnsureCoreWebView2Async(_webViewEnvironment);
        var core = DirectChatView.CoreWebView2;
        var formulaRoot = Path.Combine(AppContext.BaseDirectory, "formula-renderer");
        var rendererRoot = Path.Combine(AppContext.BaseDirectory, "renderer");
        // WebView2 拒绝映射到不存在的目录：本地渲染资源随构建输出复制，先确保目录存在。
        Directory.CreateDirectory(rendererRoot);
        core.SetVirtualHostNameToFolderMapping("formula.local", formulaRoot, CoreWebView2HostResourceAccessKind.DenyCors);
        core.SetVirtualHostNameToFolderMapping("renderer.local", rendererRoot, CoreWebView2HostResourceAccessKind.DenyCors);
        core.WebMessageReceived += DirectChatView_WebMessageReceived;
        core.NavigationStarting += DirectChatView_NavigationStarting;
        core.NavigationCompleted += DirectChatView_NavigationCompleted;
        core.ProcessFailed += DirectChatView_ProcessFailed;
        _directChatRendererInitialized = true;
        core.Navigate("https://renderer.local/direct-chat.html");
    }

    private void DirectChatView_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            // SPEC 3.1：页面通过 postMessage({ ... }) 发送的是 JSON 对象，主机必须以
            // JSON 方式（WebMessageAsJson 属性）读取；字符串 API 只适用于字符串消息，
            // 混用会导致 ready/rendered 等握手永远无法被主机看到。
            var json = TryReadWebMessageJson(e);
            if (json is null) return;
            var message = JsonSerializer.Deserialize<DirectChatRendererMessage>(
                json,
                ReaderMessageJsonOptions);
            if (message is null) return;
            switch (message.Type)
            {
                case "ready":
                    _directChatRendererReady = true;
                    // 渲染器就绪：若流式期间已降级显示原文，恢复 WebView 展示并补发积压内容。
                    if (_directChatStreamFallbackShown)
                    {
                        _directChatStreamFallbackShown = false;
                        HideRenderFallback();
                    }
                    FlushPendingDirectChatMessages();
                    break;
                case "rendered":
                    // 呈现端确认已收到并显示富文本：此时才写“完成”状态（SPEC 3.5）。
                    if (message.AnswerId == _directChatOperationId && _pendingDirectChatCompletion is { } completion)
                    {
                        DirectChatStatusText.Text = completion;
                        _pendingDirectChatCompletion = null;
                    }
                    break;
                case "render-error":
                    RecordRenderDiagnostic(
                        $"page-error answerId={message.AnswerId?.ToString() ?? "?"} message={TruncateDiagnostic(message.Message ?? string.Empty)}");
                    break;
            }
        }
        catch (JsonException)
        {
            // 忽略畸形消息；只信任本地固定渲染页面的协议消息。
        }
    }

    /// <summary>
    /// 只对首次初始化导航做失败区分：OperationCanceled 属于正常情形（窗口关闭/被新导航替换），
    /// 静默处理；其余失败才记录诊断并降级。此后的内容更新全部走 WebMessage，不存在“排版导航失败”。
    /// </summary>
    private void DirectChatView_NavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (args.IsSuccess) return;
        if (args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled) return;
        RecordRenderDiagnostic(
            $"init-nav error={args.WebErrorStatus} restored=fallback");
        Dispatcher.Invoke(() =>
        {
            var fallbackText = _lastDirectChatRender?.Text ?? _directChatStreamRaw;
            if (!string.IsNullOrWhiteSpace(fallbackText))
                ShowRenderFallback(fallbackText);
            else
                DirectChatStatusText.Text = "排版渲染组件初始化失败：可重新提问，或使用“重试排版/复制原文”降级路径。";
        });
    }

    private void DirectChatView_ProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs args)
    {
        _directChatRendererReady = false;
        RecordRenderDiagnostic(
            $"process-failed kind={args.ProcessFailedKind} exitCode={args.ExitCode} restored=fallback");
        Dispatcher.Invoke(() =>
        {
            var fallbackText = _lastDirectChatRender?.Text ?? _directChatStreamRaw;
            if (!string.IsNullOrWhiteSpace(fallbackText))
                ShowRenderFallback(fallbackText);
        });
    }

    /// <summary>渲染器未 ready 时把消息放入积压队列；ready 后按序补发。</summary>
    private void SendDirectChatRendererAsync(string json)
    {
        if (DirectChatView.CoreWebView2 is null || !_directChatRendererReady)
        {
            QueueDirectChatMessage(json, isStreamSnapshot: false);
            return;
        }
        try
        {
            DirectChatView.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch (InvalidOperationException)
        {
            QueueDirectChatMessage(json, isStreamSnapshot: false);
        }
    }

    private void QueueDirectChatMessage(string json, bool isStreamSnapshot)
    {
        // 流式快照（version=0）是中间态，入队时只保留最新一份；clear/render/status 按序保留。
        if (isStreamSnapshot)
            _directChatPendingMessages.RemoveAll(item => item.IsStreamSnapshot);
        _directChatPendingMessages.Add((json, isStreamSnapshot));
        if (_directChatPendingMessages.Count > 16)
            _directChatPendingMessages.RemoveAt(0);
    }

    private void FlushPendingDirectChatMessages()
    {
        if (!_directChatRendererReady || DirectChatView.CoreWebView2 is null) return;
        var pending = _directChatPendingMessages.ToList();
        _directChatPendingMessages.Clear();
        foreach (var item in pending)
        {
            try
            {
                DirectChatView.CoreWebView2.PostWebMessageAsJson(item.Json);
            }
            catch (InvalidOperationException)
            {
                break;
            }
        }
    }

    /// <summary>流式快照按批投递（由 100ms 定时器调用）：同一渲染管线的正文注入，内容未变不重复发送。</summary>
    private void FlushDirectChatStreaming(int operationId, string raw)
    {
        if (operationId != _directChatOperationId) return;
        try
        {
            // 保留最近流式原文：渲染器未就绪/进程失败时用它做安全降级，避免白屏。
            _directChatStreamRaw = raw;
            var html = DirectChatHtmlRenderer.RenderBody(raw, []);
            if (string.Equals(html, _lastSentStreamHtml, StringComparison.Ordinal)) return;
            _lastSentStreamHtml = html;
            var payload = new
            {
                type = "render",
                answerId = operationId,
                version = 0,
                html
            };
            var json = JsonSerializer.Serialize(payload);
            if (DirectChatView.CoreWebView2 is null || !_directChatRendererReady)
            {
                QueueDirectChatMessage(json, isStreamSnapshot: true);
                // SPEC 3.2：150ms 内必须有可见原文/安全降级；未 ready 时把收到的文本降级显示。
                EnsureStreamFallbackVisible(raw);
                return;
            }
            try
            {
                DirectChatView.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch (InvalidOperationException)
            {
                QueueDirectChatMessage(json, isStreamSnapshot: true);
            }
        }
        catch (Exception exception)
        {
            RecordRenderDiagnostic($"stream-render-failed answerId={operationId} message={TruncateDiagnostic(exception.GetBaseException().Message)}");
        }
    }

    /// <summary>渲染器未就绪时把最近流式原文降级显示到 RichTextBox，保证答案区不白屏（SPEC 3.2）。</summary>
    private void EnsureStreamFallbackVisible(string raw)
    {
        if (_directChatStreamFallbackShown) return;
        _directChatStreamFallbackShown = true;
        DirectChatView.Visibility = Visibility.Collapsed;
        DirectChatAnswerBox.Visibility = Visibility.Visible;
        SetDirectChatPlainText(raw);
    }

    /// <summary>页面内单行阶段状态（连接/接收/整理引用/完成）；空文本时隐藏，不占据答案空间。</summary>
    private void SetDirectChatStage(string stage, int operationId)
    {
        var payload = new { type = "status", answerId = operationId, text = stage };
        SendDirectChatRendererAsync(JsonSerializer.Serialize(payload));
    }

    /// <summary>渲染故障降级：显示原始文本 RichTextBox 与重试/复制路径；不重新发送 AI 请求。</summary>
    private void ShowRenderFallback(string text)
    {
        DirectChatView.Visibility = Visibility.Collapsed;
        DirectChatAnswerBox.Visibility = Visibility.Visible;
        SetDirectChatPlainText(text);
        RenderFailurePanel.Visibility = Visibility.Visible;
        DirectChatStatusText.Text = "排版渲染失败：已保留原始回答。可点击“重试排版”，或“复制原文”用于人工核验。";
    }

    private void HideRenderFallback()
    {
        RenderFailurePanel.Visibility = Visibility.Collapsed;
        DirectChatAnswerBox.Visibility = Visibility.Collapsed;
        DirectChatView.Visibility = Visibility.Visible;
    }

    private async void RetryRenderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastDirectChatRender is not { } last) return;
        DirectChatStatusText.Text = "正在重试排版…";
        HideRenderFallback();
        await ShowDirectChatFinalAnswerAsync(last.Text, last.Resolutions, _directChatOperationId);
        DirectChatStatusText.Text = "已重试排版（未重新发送 AI 请求）。";
    }

    private void CopyRawAnswerButton_Click(object sender, RoutedEventArgs e)
    {
        var text = _lastDirectChatRender?.Text ?? ReadRichTextBoxText(DirectChatAnswerBox);
        if (string.IsNullOrWhiteSpace(text)) return;
        Clipboard.SetText(text);
        DirectChatStatusText.Text = "已复制原始回答到剪贴板。";
    }

    private static string ReadRichTextBoxText(RichTextBox box)
    {
        var range = new TextRange(box.Document.ContentStart, box.Document.ContentEnd);
        return range.Text;
    }

    private static readonly object RenderDiagnosticsGate = new();

    /// <summary>
    /// 记录本地渲染诊断：时间、答案/版本、内容长度、表格/公式/引用数量、WebErrorStatus/ProcessFailedKind、
    /// 恢复结果。绝不记录 API Key 或任何凭据。
    /// </summary>
    private void RecordRenderDiagnostic(string message)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StructSpecAssistant-Test",
                "logs");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "direct-chat-render.log");
            lock (RenderDiagnosticsGate)
            {
                File.AppendAllText(path, $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // 诊断失败不得影响主流程。
        }
    }

    private static string TruncateDiagnostic(string value) => value.Length <= 240 ? value : value[..240] + "…";

    private static int CountTableRows(string text) =>
        text.Split('\n').Count(line => line.Trim().StartsWith('|') && line.Count(character => character == '|') >= 2);

    // 这里只用于诊断计数，不能让一条辅助正则阻断整个窗口初始化。
    private static int CountLatexSpans(string text) =>
        text.Split(["\\(", "\\)", "\\[", "\\]"], StringSplitOptions.None).Length - 1;

    /// <summary>只允许 renderer.local / formula.local 静态资源与本页；structspec-ref://N 转为引用导航并取消浏览器导航。</summary>
    private void DirectChatView_NavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs args)
    {
        if (args.Uri.StartsWith("structspec-ref://", StringComparison.OrdinalIgnoreCase))
        {
            args.Cancel = true;
            if (int.TryParse(args.Uri["structspec-ref://".Length..], out var index) &&
                index >= 0 && index < _directChatResolutions.Count)
            {
                var resolution = _directChatResolutions[index];
                if (resolution.State == CitationState.Resolved)
                {
                    // 消费已解析的不可变引用地址：打开地址中精确的 reader-cache 文档，
                    // 不再按名称/条号重新匹配或重新搜索。
                    if (resolution.Address is { } address)
                        _ = OpenCitationAddressAsync(address);
                    else if (!string.IsNullOrWhiteSpace(resolution.SourcePath) &&
                             !string.IsNullOrWhiteSpace(resolution.Anchor))
                        NavigateToSource(resolution.SourcePath, resolution.Anchor);
                }
                // Possible/Pending 引用在渲染端已是不可点击的“可能对应/待定位”文本（SPEC 2.4）；
                // 即使旧页面残留链接也一律忽略，绝不打开错误规范或假装已定位。
            }
            return;
        }
        if (!args.Uri.StartsWith("https://renderer.local/", StringComparison.OrdinalIgnoreCase) &&
            !args.Uri.StartsWith("https://formula.local/", StringComparison.OrdinalIgnoreCase) &&
            !args.Uri.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase))
            args.Cancel = true;
    }

    /// <summary>
    /// 按不可变引用地址打开 reader.local 下精确的缓存文档并定位到精确 source+anchor。
    /// 不按键/名称/条号做任何搜索；地址中的 CacheFileName/SourcePath/Anchor 即唯一目标。
    /// 打开失败时（导航失败或 gotoSource 返回 false）明确显示失败状态，不把先前文档呈现为成功。
    /// </summary>
    private async Task OpenCitationAddressAsync(CitationAddress address)
    {
        // AI 工作台内按不可变引用地址打开原文 → 自动展开原文证据栏。
        if (_aiWorkspaceActive) SetReaderEvidencePanel(open: true);
        if (string.IsNullOrWhiteSpace(address.CacheFileName) ||
            string.IsNullOrWhiteSpace(address.SourcePath)) return;
        _readerNavigationCancellation?.Cancel();
        _readerNavigationCancellation?.Dispose();
        var readerCancellation = _readerNavigationCancellation = new CancellationTokenSource();
        var readerToken = readerCancellation.Token;
        var entry = _standardEntries.FirstOrDefault(item =>
            string.Equals(item.Document.Key, address.StandardKey, StringComparison.Ordinal));
        if (entry is not null)
        {
            entry.UseCount++;
            entry.LastUsedUtc = DateTimeOffset.UtcNow;
            await _workspaceStore.RecordStandardUseAsync(address.StandardKey);
        }
        var navigationVersion = Interlocked.Increment(ref _readerNavigationVersion);
        // 标准列表选择与章节状态只在导航目标为该地址对应的标准时同步。
        var standard = new StandardDocument(
            address.StandardKey,
            address.StandardName,
            0,
            0,
            0,
            0,
            address.SourcePath);
        await PrepareNavigationSyncAsync(standard, []);
        StatusText.Text = $"正在定位《{address.StandardName}》原文…";
        await NavigateReaderDocumentAsync(
            address.StandardKey,
            address.StandardName,
            address.CacheFileName,
            address.SourcePath,
            address.Anchor,
            navigationVersion,
            readerToken);
    }

    private void AddDirectChatHistory(string question, string answer)
    {
        _directChatHistory.Add($"问：{question}");
        var concise = string.Concat(answer.Split('\n').Take(3));
        if (concise.Length > 220) concise = concise[..220] + "…";
        _directChatHistory.Add($"答：{concise}");
        while (_directChatHistory.Count > MaxDirectChatHistoryTurns * 2)
            _directChatHistory.RemoveAt(0);
    }

    private void QuickQuestionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string question })
        {
            QuestionBox.Text = question;
            QuestionBox.Focus();
            QuestionBox.CaretIndex = QuestionBox.Text.Length;
        }
    }

    private void DeepCheckButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(QuestionBox.Text))
        {
            QuestionBox.Focus();
            return;
        }
        SelectComboTag(AiAnswerModeBox, AiAnswerMode.Checklist.ToString());
        AskButton_Click(sender, e);
    }

    private void AnswerPointNavigateButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: AnswerPointCard point } && point.Citations.Count > 0)
            NavigateToSource(point.Citations[0].SourcePath, point.Citations[0].Anchor);
    }

    private void RefinementPromptButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string prompt }) return;
        QuestionBox.Text = prompt;
        QuestionBox.Focus();
        QuestionBox.CaretIndex = QuestionBox.Text.Length;
    }

    private void FactNavigateButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: GroundedFact fact }) return;
        var result = _lastSearch.FirstOrDefault(item => string.Equals(EvidenceCitationId.Create(item), fact.CitationId, StringComparison.Ordinal));
        if (result is not null) NavigateToSource(result.SourcePath, result.Anchor);
    }

    private async void NavigateToSource(string sourcePath, string anchor)
    {
        // AI 工作台内点击可靠引用 → 自动展开原文证据栏（默认收起，不固定占用）。
        if (_aiWorkspaceActive) SetReaderEvidencePanel(open: true);
        if (_database is null || string.IsNullOrWhiteSpace(sourcePath)) return;
        try
        {
            var normalized = sourcePath.Replace('\\', '/').TrimStart('/');
            var standardKey = StandardIdentity.KeyFromSourcePath(normalized);
            // 1) 直接查 ReaderCatalog（sourcePath 第一层文件夹键）：命中即打开已经编译
            //    好的 reader-cache 文件，传 source + anchor；不按条号/名称模糊匹配、
            //    不重编译、不依赖当前选择的标准回退。
            var readerDocument = _readerCatalog is null
                ? null
                : await _readerCatalog.FindByKeyAsync(standardKey);
            if (readerDocument is not null)
            {
                await OpenCachedReaderDocumentAsync(readerDocument, normalized, anchor);
                return;
            }
            // 2) 旧路径：SQLite 标准目录（有 pages 的标准仍走 ContinuousReaderCompiler）。
            var standard = _standards.FirstOrDefault(item =>
                string.Equals(item.Key, standardKey, StringComparison.Ordinal));
            if (standard is null)
            {
                await LoadStandardsAsync();
                standard = _standards.FirstOrDefault(item =>
                    string.Equals(item.Key, standardKey, StringComparison.Ordinal));
            }
            if (standard is null)
                throw new InvalidOperationException("目标规范不存在或原文锚点不存在。");
            await OpenStandardAsync(standard, normalized, anchor);
        }
        catch (Exception exception)
        {
            StatusText.Text = $"无法打开目标原文：{exception.Message}";
        }
    }

    private async Task OpenStandardAsync(StandardDocument standard, string sourcePath, string anchor)
    {
        if (_database is null) return;
        var normalizedSource = sourcePath.Replace('\\', '/').TrimStart('/');
        var pages = await _database.GetStandardPagesAsync(standard.Key);
        if (pages.Count == 0)
        {
            // Reader-only 标准：SQLite 无页面记录，但 reader-cache 已有编译好的文档，
            // 直接打开现存缓存，不重编译、不依赖 DB 页面记录。
            var readerDocument = _readerCatalog is null
                ? null
                : await _readerCatalog.FindByKeyAsync(standard.Key);
            if (readerDocument is null)
                throw new InvalidOperationException("该规范没有可阅读页面。");
            await OpenCachedReaderDocumentAsync(readerDocument, normalizedSource, anchor);
            return;
        }
        _readerNavigationCancellation?.Cancel();
        _readerNavigationCancellation?.Dispose();
        var readerCancellation = _readerNavigationCancellation = new CancellationTokenSource();
        var readerToken = readerCancellation.Token;
        var entry = _standardEntries.FirstOrDefault(item =>
            string.Equals(item.Document.Key, standard.Key, StringComparison.Ordinal));
        if (entry is not null)
        {
            entry.UseCount++;
            entry.LastUsedUtc = DateTimeOffset.UtcNow;
            await _workspaceStore.RecordStandardUseAsync(standard.Key);
        }
        var navigationVersion = Interlocked.Increment(ref _readerNavigationVersion);
        await PrepareNavigationSyncAsync(standard, pages);

        StatusText.Text = $"正在准备《{standard.Name}》整本连续原文…";
        // HTML parsing/rewriting is CPU-heavy for a full standard.  Keep it off
        // the Dispatcher so opening a long standard does not freeze scrolling or
        // make Windows mark the window as unresponsive.
        CompiledReaderDocument document;
        try
        {
            document = await Task.Run(
                () => _readerCompiler.CompileAsync(
                    _libraryPath,
                    _readerCacheRoot,
                    standard,
                    pages,
                    cancellationToken: readerToken),
                readerToken);
        }
        catch (OperationCanceledException) when (readerToken.IsCancellationRequested)
        {
            return;
        }
        if (readerToken.IsCancellationRequested || navigationVersion != _readerNavigationVersion) return;
        CurrentStandardText.Text = standard.Name;
        ReadingPositionText.Text = $"共 {document.PageCount} 页 · 选择条文或章节可直接定位，页面可连续上下滚动";
        await NavigateReaderDocumentAsync(
            standard.Key,
            standard.Name,
            document.FileName,
            normalizedSource,
            anchor,
            navigationVersion,
            readerToken);
    }

    /// <summary>
    /// 直接打开 ReaderCatalog 中已编译好的 reader-cache 文件（Reader-only 标准）。
    /// 阅读状态与章节目录下章节可为空，但必须可连续阅读和 SourcePath+Anchor 定位。
    /// </summary>
    private async Task OpenCachedReaderDocumentAsync(
        ReaderDocument readerDocument,
        string sourcePath,
        string anchor)
    {
        _readerNavigationCancellation?.Cancel();
        _readerNavigationCancellation?.Dispose();
        var readerCancellation = _readerNavigationCancellation = new CancellationTokenSource();
        var readerToken = readerCancellation.Token;
        var entry = _standardEntries.FirstOrDefault(item =>
            string.Equals(item.Document.Key, readerDocument.Key, StringComparison.Ordinal));
        if (entry is not null)
        {
            entry.UseCount++;
            entry.LastUsedUtc = DateTimeOffset.UtcNow;
            await _workspaceStore.RecordStandardUseAsync(readerDocument.Key);
        }
        var navigationVersion = Interlocked.Increment(ref _readerNavigationVersion);
        var standard = new StandardDocument(
            readerDocument.Key,
            readerDocument.Name,
            readerDocument.PageCount,
            0,
            0,
            0,
            readerDocument.FirstSourcePath);
        await PrepareNavigationSyncAsync(standard, []);
        StatusText.Text = $"正在准备《{readerDocument.Name}》整本连续原文…";
        await NavigateReaderDocumentAsync(
            readerDocument.Key,
            readerDocument.Name,
            readerDocument.CacheFileName,
            sourcePath,
            anchor,
            navigationVersion,
            readerToken);
    }

    /// <summary>
    /// 把 webview 导航到 reader.local 映射下的缓存文件并执行 window.gotoSource 定位。
    /// 沿用现有 reader.local 映射与 gotoSource 协议；锚点定位失败时明确提示，不静默成功。
    /// </summary>
    private async Task NavigateReaderDocumentAsync(
        string standardKey,
        string standardName,
        string cacheFileName,
        string sourcePath,
        string anchor,
        int navigationVersion,
        CancellationToken readerToken)
    {
        if (Reader.CoreWebView2 is null) await Reader.EnsureCoreWebView2Async(_webViewEnvironment);
        var readerCore = Reader.CoreWebView2 ?? throw new InvalidOperationException("规范阅读器尚未初始化。");
        if (_readerDocumentReady &&
            string.Equals(_currentStandardKey, standardKey, StringComparison.Ordinal) &&
            Reader.Source is not null)
        {
            var sourceJson = JsonSerializer.Serialize(sourcePath);
            var anchorJson = JsonSerializer.Serialize(anchor ?? string.Empty);
            var located = await readerCore.ExecuteScriptAsync($"window.gotoSource({sourceJson},{anchorJson})");
            if (string.Equals(located, "true", StringComparison.OrdinalIgnoreCase))
            {
                StatusText.Text = $"已定位《{standardName}》原文，可继续上下滚动浏览。";
                return;
            }
        }

        if (!string.Equals(_currentStandardKey, standardKey, StringComparison.Ordinal))
        {
            _showOriginalPages = false;
            OriginalViewToggleButton.Content = "查看原版";
        }
        _currentStandardKey = standardKey;
        var sourceQuery = Uri.EscapeDataString(sourcePath);
        var anchorQuery = Uri.EscapeDataString(anchor ?? string.Empty);
        var navigationCompletion = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<CoreWebView2NavigationCompletedEventArgs>? navigationHandler = null;
        navigationHandler = (_, args) => navigationCompletion.TrySetResult(args.IsSuccess);
        Reader.NavigationCompleted += navigationHandler;
        Reader.Source = new Uri($"https://reader.local/{cacheFileName}?source={sourceQuery}&anchor={anchorQuery}");
        try
        {
            bool completed;
            try
            {
                completed = await navigationCompletion.Task.WaitAsync(TimeSpan.FromSeconds(20), readerToken);
            }
            catch (OperationCanceledException) when (readerToken.IsCancellationRequested)
            {
                return;
            }
            if (!completed || navigationVersion != _readerNavigationVersion) return;
            var sourceJson = JsonSerializer.Serialize(sourcePath);
            var anchorJson = JsonSerializer.Serialize(anchor ?? string.Empty);
            var located = await readerCore.ExecuteScriptAsync($"window.gotoSource({sourceJson},{anchorJson})");
            if (string.Equals(located, "true", StringComparison.OrdinalIgnoreCase))
                StatusText.Text = $"已定位《{standardName}》原文，可继续上下滚动浏览。";
            else
                StatusText.Text = $"已打开《{standardName}》原文，但未找到目标锚点（原文锚点不存在）。";
        }
        finally
        {
            Reader.NavigationCompleted -= navigationHandler;
        }
    }

    private async void OriginalViewToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_readerDocumentReady || Reader.CoreWebView2 is null) return;
        _showOriginalPages = !_showOriginalPages;
        var showJson = _showOriginalPages ? "true" : "false";
        var result = await Reader.CoreWebView2.ExecuteScriptAsync($"window.setOriginalMode({showJson})");
        if (!string.Equals(result, showJson, StringComparison.OrdinalIgnoreCase))
        {
            _showOriginalPages = !_showOriginalPages;
            return;
        }
        OriginalViewToggleButton.Content = _showOriginalPages ? "返回整理版" : "查看原版";
        ReadingPositionText.Text = _showOriginalPages
            ? "原版模式 · 保留原始页面结构与公式图片，仍可连续上下滚动"
            : "整理版模式 · 条文、表格与公式已统一排版，可连续上下滚动";
    }

    private async void StandardsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        await OpenSelectedStandardAsync();
    }

    private async void OpenSelectedStandard_Click(object sender, RoutedEventArgs e)
    {
        await OpenSelectedStandardAsync();
    }

    private async Task OpenSelectedStandardAsync()
    {
        if (StandardsList.SelectedItem is not StandardListEntry entry ||
            entry.Document is not { } standard ||
            string.IsNullOrWhiteSpace(standard.FirstSourcePath)) return;
        await OpenStandardAsync(standard, standard.FirstSourcePath, string.Empty);
    }

    private async Task LoadStandardsAsync()
    {
        if (_database is null) return;
        var standards = (await _database.GetStandardDocumentsAsync()).ToList();
        // 合并 ReaderCatalog 独有标准：SQLite 记录保留原统计数据；Reader-only 标准
        // 至少显示真实页数，并可勾选、打开、定位。按键去重，不可重复。
        if (_readerCatalog is not null)
        {
            var existingKeys = new HashSet<string>(standards.Select(item => item.Key), StringComparer.Ordinal);
            foreach (var document in await _readerCatalog.GetDocumentsAsync())
            {
                if (existingKeys.Contains(document.Key)) continue;
                standards.Add(new StandardDocument(
                    document.Key,
                    document.Name,
                    document.PageCount,
                    0,
                    0,
                    0,
                    document.FirstSourcePath));
                existingKeys.Add(document.Key);
            }
            standards.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.Ordinal));
        }
        var saved = (await _workspaceStore.GetStandardPreferencesAsync())
            .ToDictionary(item => item.StandardKey, StringComparer.Ordinal);
        var hasSavedPreferences = saved.Count > 0;
        _loadingPreferences = true;
        _standards.Clear();
        _standardEntries.Clear();
        var order = 0;
        foreach (var standard in standards)
        {
            _standards.Add(standard);
            saved.TryGetValue(standard.Key, out var preference);
            var recommendedRank = GetRecommendedRank(standard.Name);
            _standardEntries.Add(new StandardListEntry(
                standard,
                preference?.IsSelected ?? (!hasSavedPreferences && recommendedRank < RecommendedStandardNames.Length),
                preference?.IsPinned ?? false,
                preference?.CustomOrder ?? order++,
                preference?.UseCount ?? 0,
                preference?.LastUsedUtc,
                recommendedRank));
        }
        _loadingPreferences = false;
        if (!hasSavedPreferences)
            await SaveStandardSelectionAsync();
        ApplyStandardSort();
        _standardsView?.Refresh();
        UpdateStandardsSummary();
    }

    private bool FilterStandard(object item)
    {
        if (item is not StandardListEntry entry) return false;
        var standard = entry.Document;
        var terms = (StandardSearchBox?.Text ?? string.Empty)
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return terms.All(term =>
            standard.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            standard.Key.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private void StandardSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _standardsView?.Refresh();
        UpdateStandardsSummary();
    }

    private void UpdateStandardsSummary()
    {
        var visible = _standardsView?.Cast<object>().Count() ?? _standards.Count;
        var selected = _standardEntries.Count(item => item.IsSelected);
        StandardsSummaryText.Text = $"显示 {visible} / {_standards.Count} 本规范；已勾选 {selected} 本。勾选用于限定检索和 AI 取证范围。";
        UpdateScopeSummary();
    }

    // ===== 回答范围面板（SPEC 1.3）：复用现有规范勾选持久化，不触碰库数据 =====

    /// <summary>刷新范围工具条与面板上的“已选 N 本”计数（与规范库页共享同一勾选集合）。</summary>
    private void UpdateScopeSummary()
    {
        var count = _standardEntries.Count(item => item.IsSelected);
        if (ScopePanelToggle is not null) ScopePanelToggle.Content = $"已选 {count} 本规范";
        if (ScopeCountText is not null) ScopeCountText.Text = $"已选 {count} 本";
    }

    private void ScopePanelToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ScopePopup.IsOpen) RefreshScopeView();
        UpdateScopeSummary();
    }

    private void ScopeSearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshScopeView();

    private void RefreshScopeView()
    {
        if (_scopeView is null) return;
        var terms = (ScopeSearchBox?.Text ?? string.Empty)
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _scopeView.Filter = item => item is StandardListEntry entry &&
            terms.All(term => entry.Document.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                              entry.Document.Key.Contains(term, StringComparison.OrdinalIgnoreCase));
        _scopeView.Refresh();
        UpdateScopeSummary();
    }

    private async void ScopeRecommendedButton_Click(object sender, RoutedEventArgs e) =>
        await SetStandardSelectionAsync(item => item.RecommendedRank < RecommendedStandardNames.Length);

    private async void ScopeAllStandardsButton_Click(object sender, RoutedEventArgs e) =>
        await SetStandardSelectionAsync(_ => true);

    private async void ScopeCurrentStandardButton_Click(object sender, RoutedEventArgs e)
    {
        if (StandardsList.SelectedItem is not StandardListEntry current)
        {
            ScopeHintText.Text = "“仅当前规范”需要先在“规范库”中选中一本规范，再点击此按钮。";
            return;
        }
        await SetStandardSelectionAsync(item => ReferenceEquals(item, current));
    }

    // ===== 顶部历史 / 设置入口（SPEC 1.1）：弹窗不常驻占用 AI 回答空间 =====

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => SettingsPopup.IsOpen = !SettingsPopup.IsOpen;

    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        HistoryPopupList.ItemsSource = null;
        HistoryPopupList.ItemsSource = _history;
        HistoryPopup.IsOpen = !HistoryPopup.IsOpen;
    }

    private void HistoryItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: WorkspaceHistory history }) return;
        DirectChatBox.Text = history.Question;
        DirectChatBox.Focus();
        DirectChatBox.CaretIndex = DirectChatBox.Text.Length;
        HistoryPopup.IsOpen = false;
    }

    private async void StandardsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingReaderSelection) return;
        _chapters.Clear();
        if (_database is null || StandardsList.SelectedItem is not StandardListEntry entry) return;
        try
        {
            await LoadChaptersAsync(entry.Document);
            StatusText.Text = _chapters.Count == 0
                ? $"《{entry.Document.Name}》没有可识别的条文章节，可直接打开整本浏览。"
                : $"《{entry.Document.Name}》共 {_chapters.Count} 个章节入口。";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"章节目录读取失败：{exception.Message}";
        }
    }

    private async void ChapterTree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_syncingReaderSelection) return;
        if (e.NewValue is not StandardChapter chapter ||
            StandardsList.SelectedItem is not StandardListEntry entry) return;
        await OpenStandardAsync(entry.Document, chapter.FirstSourcePath, chapter.Anchor);
    }

    private async Task LoadChaptersAsync(StandardDocument standard)
    {
        if (_database is null) return;
        _chapters.Clear();
        foreach (var chapter in await _database.GetStandardOutlineAsync(standard.Key))
            _chapters.Add(chapter);
    }

    private async Task PrepareNavigationSyncAsync(
        StandardDocument standard,
        IReadOnlyList<ReadingPage> pages)
    {
        _currentPagePositions.Clear();
        foreach (var page in pages)
            _currentPagePositions[page.SourcePath.Replace('\\', '/').TrimStart('/')] = page.Position;
        _currentReaderPageCount = pages.Count;

        var entry = _standardEntries.FirstOrDefault(item =>
            string.Equals(item.Document.Key, standard.Key, StringComparison.Ordinal));
        _syncingReaderSelection = true;
        try
        {
            if (entry is not null)
            {
                StandardsList.SelectedItem = entry;
                StandardsList.ScrollIntoView(entry);
            }
            await LoadChaptersAsync(standard);
            _currentChapterPositions.Clear();
            foreach (var chapter in _chapters)
            {
                var source = chapter.FirstSourcePath.Replace('\\', '/').TrimStart('/');
                if (_currentPagePositions.TryGetValue(source, out var position))
                    _currentChapterPositions.Add((chapter, position));
            }
            _currentChapterPositions.Sort((left, right) => left.Position.CompareTo(right.Position));
        }
        finally
        {
            _syncingReaderSelection = false;
        }
    }

    private void SyncReaderNavigation(ReaderPositionMessage message)
    {
        var normalized = message.Source.Replace('\\', '/').TrimStart('/');
        var position = message.Position > 0
            ? message.Position
            : _currentPagePositions.GetValueOrDefault(normalized);
        if (position <= 0) return;

        var entry = _standardEntries.FirstOrDefault(item =>
            string.Equals(item.Document.Key, _currentStandardKey, StringComparison.Ordinal));
        var chapter = _currentChapterPositions
            .Where(item => item.Position <= position)
            .Select(item => item.Chapter)
            .LastOrDefault();

        _syncingReaderSelection = true;
        try
        {
            if (entry is not null && !ReferenceEquals(StandardsList.SelectedItem, entry))
            {
                StandardsList.SelectedItem = entry;
                StandardsList.ScrollIntoView(entry);
            }
            if (chapter is not null)
                SelectChapterInTree(chapter);
        }
        finally
        {
            _syncingReaderSelection = false;
        }

        var total = message.Total > 0 ? message.Total : _currentReaderPageCount;
        var chapterText = chapter is null ? "未识别章节" : chapter.Title;
        var clauseText = FormatClauseAnchor(message.Anchor);
        CurrentStandardText.Text = entry?.Document.Name ?? CurrentStandardText.Text;
        ReadingPositionText.Text =
            $"原第 {position}/{total} 页 · {chapterText}{(string.IsNullOrWhiteSpace(clauseText) ? string.Empty : $" · {clauseText}")}";
    }

    private void SelectChapterInTree(StandardChapter chapter)
    {
        ChapterTree.UpdateLayout();
        if (ChapterTree.ItemContainerGenerator.ContainerFromItem(chapter) is TreeViewItem container)
        {
            container.IsSelected = true;
            container.BringIntoView();
        }
    }

    private static string FormatClauseAnchor(string? anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor)) return string.Empty;
        var value = anchor.StartsWith("clause-", StringComparison.OrdinalIgnoreCase)
            ? anchor["clause-".Length..]
            : anchor;
        value = value.Replace('-', '.');
        return string.IsNullOrWhiteSpace(value) ? string.Empty : $"条文 {value}";
    }

    private static string DescribeResultMix(IReadOnlyList<SearchResult> results)
    {
        var clauses = results.Count(item => item.ContentKind == "Clause");
        var tables = results.Count(item => item.ContentKind == "Table");
        var formulas = results.Count(item => item.ContentKind is "Formula" or "Figure");
        var standards = results.Select(item => item.StandardName).Distinct(StringComparer.Ordinal).Count();
        return $"命中 {standards} 本规范：条文 {clauses} · 表格 {tables} · 公式/图片 {formulas}。条文优先显示。";
    }

    private static string BuildStreamingDraftPreview(string raw)
    {
        var conclusion = TryReadPartialJsonString(raw, "conclusion");
        var points = Regex.Matches(raw, "\\\"text\\\"\\s*:\\s*\\\"(?<value>(?:\\\\.|[^\\\"\\\\])*)", RegexOptions.CultureInvariant)
            .Select(match => UnescapePartialJson(match.Groups["value"].Value))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .Take(8)
            .ToList();

        var preview = new StringBuilder("AI 草稿（正在生成，尚未核验）\n\n");
        preview.Append(string.IsNullOrWhiteSpace(conclusion) ? "正在整理工程结论…" : conclusion.Trim());
        if (points.Count > 0)
        {
            preview.Append("\n\n正在形成的要点：");
            foreach (var point in points)
                preview.Append("\n• ").Append(point.Trim());
        }
        return preview.ToString();
    }

    private static string? TryReadPartialJsonString(string raw, string property)
    {
        var match = Regex.Match(raw,
            $"\\\"{Regex.Escape(property)}\\\"\\s*:\\s*\\\"(?<value>(?:\\\\.|[^\\\"\\\\])*)",
            RegexOptions.CultureInvariant);
        return match.Success ? UnescapePartialJson(match.Groups["value"].Value) : null;
    }

    private static string UnescapePartialJson(string value)
    {
        try
        {
            return JsonSerializer.Deserialize<string>($"\"{value}\"") ?? value;
        }
        catch (JsonException)
        {
            return value.Replace("\\n", "\n", StringComparison.Ordinal)
                .Replace("\\\"", "\"", StringComparison.Ordinal)
                .Replace("\\\\", "\\", StringComparison.Ordinal);
        }
    }

    private async Task PersistHistoryAsync(WorkspaceHistory history)
    {
        try
        {
            await _workspaceStore.AddHistoryAsync(history);
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Unable to persist AI history: {exception.Message}");
        }
    }

    private async Task LoadWorkspaceAsync()
    {
        _loadingPreferences = true;
        _searchPreferences = await _workspaceStore.GetSearchPreferencesAsync();
        SelectComboTag(ManualScopeBox, _searchPreferences.ManualScope.ToString());
        SelectComboTag(AiScopeBox, _searchPreferences.AiScope.ToString());
        SelectComboTag(StandardSortBox, _searchPreferences.SortMode.ToString());
        IncludeExplanationCheckBox.IsChecked = _searchPreferences.IncludeExplanation;
        IncludeRevisionHistoryCheckBox.IsChecked = _searchPreferences.IncludeRevisionHistory;
        _loadingPreferences = false;
        var profile = await _workspaceStore.GetProjectProfileAsync();
        ProjectNameBox.Text = profile?.Name ?? string.Empty;
        ProjectConditionsBox.Text = profile?.Conditions ?? string.Empty;
        _bookmarks.Clear(); foreach (var item in await _workspaceStore.GetBookmarksAsync()) _bookmarks.Add(item);
        _history.Clear(); foreach (var item in await _workspaceStore.GetHistoryAsync()) _history.Add(item);
        _checklist.Clear(); foreach (var item in await _workspaceStore.GetChecklistAsync()) _checklist.Add(item);
    }

    private HashSet<string> GetSelectedStandardKeys() =>
        _standardEntries.Where(item => item.IsSelected)
            .Select(item => item.Document.Key)
            .ToHashSet(StringComparer.Ordinal);

    private async void StandardCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingPreferences || !IsLoaded) return;
        await SaveStandardSelectionAsync();
        UpdateStandardsSummary();
    }

    private async Task SaveStandardSelectionAsync() =>
        await _workspaceStore.SaveStandardSelectionAsync(GetSelectedStandardKeys());

    private async void SelectAllStandards_Click(object sender, RoutedEventArgs e) =>
        await SetStandardSelectionAsync(_ => true);

    private async void ClearStandards_Click(object sender, RoutedEventArgs e) =>
        await SetStandardSelectionAsync(_ => false);

    private async void SelectRecommendedStandards_Click(object sender, RoutedEventArgs e) =>
        await SetStandardSelectionAsync(item => item.RecommendedRank < RecommendedStandardNames.Length);

    private async void SelectCurrentStandard_Click(object sender, RoutedEventArgs e)
    {
        if (StandardsList.SelectedItem is not StandardListEntry current)
        {
            StatusText.Text = "请先在规范库中选中一本规范。";
            return;
        }
        await SetStandardSelectionAsync(item => ReferenceEquals(item, current));
    }

    private async void InvertStandards_Click(object sender, RoutedEventArgs e)
    {
        _loadingPreferences = true;
        foreach (var item in _standardEntries) item.IsSelected = !item.IsSelected;
        _loadingPreferences = false;
        await SaveStandardSelectionAsync();
        UpdateStandardsSummary();
    }

    private async Task SetStandardSelectionAsync(Func<StandardListEntry, bool> selector)
    {
        _loadingPreferences = true;
        foreach (var item in _standardEntries) item.IsSelected = selector(item);
        _loadingPreferences = false;
        await SaveStandardSelectionAsync();
        UpdateStandardsSummary();
    }

    private async void TogglePinStandard_Click(object sender, RoutedEventArgs e)
    {
        if (StandardsList.SelectedItem is not StandardListEntry item) return;
        item.IsPinned = !item.IsPinned;
        await SaveStandardEntryAsync(item);
        ApplyStandardSort();
    }

    private async void MoveStandardUp_Click(object sender, RoutedEventArgs e) =>
        await MoveSelectedStandardAsync(-1);

    private async void MoveStandardDown_Click(object sender, RoutedEventArgs e) =>
        await MoveSelectedStandardAsync(1);

    private async Task MoveSelectedStandardAsync(int direction)
    {
        if (StandardsList.SelectedItem is not StandardListEntry current) return;
        var ordered = _standardEntries.OrderBy(item => item.CustomOrder).ToList();
        var index = ordered.IndexOf(current);
        var targetIndex = index + direction;
        if (index < 0 || targetIndex < 0 || targetIndex >= ordered.Count) return;
        (current.CustomOrder, ordered[targetIndex].CustomOrder) =
            (ordered[targetIndex].CustomOrder, current.CustomOrder);
        await SaveStandardEntryAsync(current);
        await SaveStandardEntryAsync(ordered[targetIndex]);
        _searchPreferences = _searchPreferences with { SortMode = StandardSortMode.Custom };
        SelectComboTag(StandardSortBox, StandardSortMode.Custom.ToString());
        await _workspaceStore.SaveSearchPreferencesAsync(_searchPreferences);
        ApplyStandardSort();
        StandardsList.SelectedItem = current;
    }

    private async void RestoreRecommendedOrder_Click(object sender, RoutedEventArgs e)
    {
        var ordered = _standardEntries
            .OrderBy(item => item.RecommendedRank)
            .ThenBy(item => item.Document.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        for (var index = 0; index < ordered.Count; index++)
        {
            ordered[index].CustomOrder = index;
            ordered[index].IsPinned = false;
            await SaveStandardEntryAsync(ordered[index]);
        }
        _searchPreferences = _searchPreferences with { SortMode = StandardSortMode.Recommended };
        SelectComboTag(StandardSortBox, StandardSortMode.Recommended.ToString());
        await _workspaceStore.SaveSearchPreferencesAsync(_searchPreferences);
        ApplyStandardSort();
    }

    private async Task SaveStandardEntryAsync(StandardListEntry item) =>
        await _workspaceStore.SaveStandardPreferenceAsync(new(
            item.Document.Key,
            item.IsSelected,
            item.IsPinned,
            item.CustomOrder,
            item.UseCount,
            item.LastUsedUtc));

    private async void StandardSortBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingPreferences || StandardSortBox.SelectedItem is not ComboBoxItem { Tag: not null } selected ||
            !Enum.TryParse<StandardSortMode>(selected.Tag.ToString(), out var mode)) return;
        _searchPreferences = _searchPreferences with { SortMode = mode };
        ApplyStandardSort();
        if (IsLoaded) await _workspaceStore.SaveSearchPreferencesAsync(_searchPreferences);
    }

    private async void SearchPreference_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingPreferences) return;
        if (ManualScopeBox is not null &&
            ManualScopeBox.SelectedItem is ComboBoxItem { Tag: not null } manual &&
            Enum.TryParse<SearchScopeMode>(manual.Tag.ToString(), out var manualMode))
            _searchPreferences = _searchPreferences with { ManualScope = manualMode };
        if (AiScopeBox is not null &&
            AiScopeBox.SelectedItem is ComboBoxItem { Tag: not null } ai &&
            Enum.TryParse<AiSearchScopeMode>(ai.Tag.ToString(), out var aiMode))
            _searchPreferences = _searchPreferences with { AiScope = aiMode };
        if (IsLoaded) await _workspaceStore.SaveSearchPreferencesAsync(_searchPreferences);
    }

    private async void SourceRoleFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingPreferences || !IsLoaded) return;
        _searchPreferences = _searchPreferences with
        {
            IncludeExplanation = IncludeExplanationCheckBox.IsChecked == true,
            IncludeRevisionHistory = IncludeRevisionHistoryCheckBox.IsChecked == true
        };
        await _workspaceStore.SaveSearchPreferencesAsync(_searchPreferences);
    }

    private void ApplyStandardSort()
    {
        if (_standardsView is ListCollectionView listView)
            listView.CustomSort = new StandardEntryComparer(_searchPreferences.SortMode);
        _standardsView?.Refresh();
    }

    private static void SelectComboTag(ComboBox comboBox, string tag)
    {
        foreach (var item in comboBox.Items.OfType<ComboBoxItem>())
        {
            if (!string.Equals(item.Tag?.ToString(), tag, StringComparison.Ordinal)) continue;
            comboBox.SelectedItem = item;
            return;
        }
    }

    private static int GetRecommendedRank(string name)
    {
        for (var index = 0; index < RecommendedStandardNames.Length; index++)
            if (name.Contains(RecommendedStandardNames[index], StringComparison.OrdinalIgnoreCase))
                return index;
        return RecommendedStandardNames.Length + 1;
    }

    private async void SaveProjectProfileButton_Click(object sender, RoutedEventArgs e)
    {
        await _workspaceStore.SaveProjectProfileAsync(ProjectNameBox.Text, ProjectConditionsBox.Text);
        StatusText.Text = "项目条件已保存在本机；后续提问会作为适用条件提示。";
    }

    private async Task LoadKnowledgeCardsAsync()
    {
        _knowledgeCards.Clear();
        foreach (var item in await _knowledgeVault.ListAsync()) _knowledgeCards.Add(item);
        if (_knowledgeCards.Count == 0)
            KnowledgePreviewBox.Text = $"知识库目录：{_knowledgeVault.RootPath}\n尚未保存知识卡。";
    }

    private async Task SaveKnowledgeCardAsync(KnowledgeCardKind kind, string title, string body, string? sourceQuestion, IReadOnlyList<KnowledgeEvidenceReference> evidence)
    {
        var draft = new KnowledgeCardDraft(
            kind,
            string.IsNullOrWhiteSpace(title) ? "未命名知识卡" : title,
            body,
            sourceQuestion,
            evidence.Count > 0 ? "含可定位依据" : "草稿待核对",
            evidence);
        var saved = await _knowledgeVault.SaveAsync(draft);
        await LoadKnowledgeCardsAsync();
        KnowledgeCardsList.SelectedItem = _knowledgeCards.FirstOrDefault(item => item.Id == saved.Id);
        StatusText.Text = $"已保存 Markdown 知识卡：{saved.Title}（{saved.EvidenceCount} 条可定位依据）。";
    }

    private async void SaveCurrentAnswerKnowledgeButton_Click(object sender, RoutedEventArgs e)
    {
        var title = string.IsNullOrWhiteSpace(KnowledgeTitleBox.Text)
            ? (!string.IsNullOrWhiteSpace(QuestionBox.Text) ? QuestionBox.Text.Trim() : AnswerTitle.Text)
            : KnowledgeTitleBox.Text.Trim();
        var answer = AnswerBox.Text.Trim();
        var note = KnowledgeNoteBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(answer) && string.IsNullOrWhiteSpace(note))
        {
            StatusText.Text = "当前没有可保存的问答或笔记。先运行测试流水线，或填写补充笔记。";
            return;
        }
        var body = string.IsNullOrWhiteSpace(note) ? answer : $"{answer}\n\n## 我的补充\n{note}";
        await SaveKnowledgeCardAsync(KnowledgeCardKind.Question, title, body, QuestionBox.Text.Trim(), CollectCurrentKnowledgeEvidence());
    }

    private async void SaveSelectedEvidenceKnowledgeButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchResult result)
        {
            StatusText.Text = "请先在左侧条文检索中选中一条结果，再建立主题卡。";
            return;
        }
        var title = string.IsNullOrWhiteSpace(KnowledgeTitleBox.Text)
            ? $"{result.StandardName} · {result.ClauseNo}"
            : KnowledgeTitleBox.Text.Trim();
        var note = KnowledgeNoteBox.Text.Trim();
        var body = $"## 原始摘录\n{result.Body}" + (string.IsNullOrWhiteSpace(note) ? string.Empty : $"\n\n## 我的补充\n{note}");
        await SaveKnowledgeCardAsync(KnowledgeCardKind.Topic, title, body, QuestionBox.Text.Trim(),
        [new KnowledgeEvidenceReference(EvidenceCitationId.Create(result), $"{result.StandardName} · {result.ClauseNo}", result.SourcePath, result.Anchor, result.ContentKind)]);
    }

    private async void SaveProjectKnowledgeButton_Click(object sender, RoutedEventArgs e)
    {
        var title = string.IsNullOrWhiteSpace(KnowledgeTitleBox.Text)
            ? (string.IsNullOrWhiteSpace(ProjectNameBox.Text) ? "项目设计笔记" : ProjectNameBox.Text.Trim())
            : KnowledgeTitleBox.Text.Trim();
        var conditions = ProjectConditionsBox.Text.Trim();
        var note = KnowledgeNoteBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(conditions) && string.IsNullOrWhiteSpace(note))
        {
            StatusText.Text = "请先填写项目条件或补充笔记。";
            return;
        }
        var body = $"## 项目条件\n{(string.IsNullOrWhiteSpace(conditions) ? "（未填写）" : conditions)}" +
                   (string.IsNullOrWhiteSpace(note) ? string.Empty : $"\n\n## 工作笔记\n{note}");
        await SaveKnowledgeCardAsync(KnowledgeCardKind.Project, title, body, QuestionBox.Text.Trim(), CollectCurrentKnowledgeEvidence());
    }

    private IReadOnlyList<KnowledgeEvidenceReference> CollectCurrentKnowledgeEvidence()
    {
        var evidence = new List<KnowledgeEvidenceReference>();
        foreach (var citation in _answerCitations)
            evidence.Add(new KnowledgeEvidenceReference($"saved:{citation.SourcePath}:{citation.Anchor}", citation.Title, citation.SourcePath, citation.Anchor, citation.ParsedContentLabel));
        foreach (var result in _preparedEvidence)
            evidence.Add(new KnowledgeEvidenceReference(EvidenceCitationId.Create(result), $"{result.StandardName} · {result.ClauseNo}", result.SourcePath, result.Anchor, result.ContentKind));
        return evidence
            .Where(item => !string.IsNullOrWhiteSpace(item.SourcePath) && !string.IsNullOrWhiteSpace(item.Anchor))
            .DistinctBy(item => $"{item.SourcePath}#{item.Anchor}")
            .ToList();
    }

    private async void RefreshKnowledgeCardsButton_Click(object sender, RoutedEventArgs e)
    {
        await LoadKnowledgeCardsAsync();
        StatusText.Text = $"已刷新知识卡：{_knowledgeCards.Count} 张。";
    }

    private void OpenKnowledgeVaultButton_Click(object sender, RoutedEventArgs e)
    {
        Process.Start(new ProcessStartInfo { FileName = _knowledgeVault.RootPath, UseShellExecute = true });
    }

    private async void KnowledgeCardsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _knowledgeEvidence.Clear();
        _selectedKnowledgeCard = KnowledgeCardsList.SelectedItem is KnowledgeCardSummary summary
            ? await _knowledgeVault.LoadAsync(summary.Id)
            : null;
        if (_selectedKnowledgeCard is null) return;
        KnowledgePreviewBox.Text = $"{_selectedKnowledgeCard.Body}\n\n---\n可定位原始依据：{_selectedKnowledgeCard.Evidence.Count} 条";
        foreach (var item in _selectedKnowledgeCard.Evidence) _knowledgeEvidence.Add(item);
    }

    private void NavigateKnowledgeEvidenceButton_Click(object sender, RoutedEventArgs e)
    {
        var evidence = _selectedKnowledgeCard?.Evidence.FirstOrDefault();
        if (evidence is null)
        {
            StatusText.Text = "此知识卡没有可定位的规范依据。";
            return;
        }
        NavigateToSource(evidence.SourcePath, evidence.Anchor);
    }

    private void KnowledgeEvidenceNavigateButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: KnowledgeEvidenceReference evidence })
            NavigateToSource(evidence.SourcePath, evidence.Anchor);
    }

    private async void BookmarkSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchResult result) { StatusText.Text = "请先选中一条检索结果。"; return; }
        await _workspaceStore.ToggleBookmarkAsync(new WorkspaceBookmark(EvidenceCitationId.Create(result), $"{result.StandardName} · {result.ClauseNo}", result.Body, DateTimeOffset.UtcNow));
        await LoadWorkspaceAsync();
    }

    private void BookmarkNavigateButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: WorkspaceBookmark bookmark })
        {
            var parts = bookmark.TargetKey.Split(':', 4);
            if (parts.Length == 4) NavigateToSource(parts[2], parts[3]);
        }
    }

    private void AddToComparisonButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchResult result) { StatusText.Text = "请先选中一条结果加入对比。"; return; }
        if (_comparisonSelection.Any(item => item.ContentKind == result.ContentKind && item.Id == result.Id)) return;
        if (_comparisonSelection.Count == 2) _comparisonSelection.RemoveAt(0);
        _comparisonSelection.Add(result);
        ComparisonText.Text = _comparisonSelection.Count < 2
            ? "已选择 1 条；再选择一条进行对比。"
            : BuildComparison(_comparisonSelection[0], _comparisonSelection[1]);
    }

    private void ClearConversationButton_Click(object sender, RoutedEventArgs e)
    {
        _lastQuestion = null;
        _answerPoints.Clear();
        StatusText.Text = "已清除追问上下文；后续问题将独立检索。";
    }

    private async void CreateChecklistButton_Click(object sender, RoutedEventArgs e)
    {
        var evidence = _answerCitations.Select((citation, index) => new ChecklistItem(
            $"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{index}",
            $"核查：{citation.Title}", "待确认", citation.Location, DateTimeOffset.UtcNow)).ToList();
        foreach (var item in evidence) await _workspaceStore.UpsertChecklistAsync(item);
        await LoadWorkspaceAsync();
        StatusText.Text = evidence.Count == 0 ? "没有可生成清单的已核验引用。" : $"已从 {evidence.Count} 条引用生成本地核查清单。";
    }

    private async void ChecklistStatusButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ChecklistItem item })
        {
            var next = item.Status == "已满足" ? "待确认" : "已满足";
            await _workspaceStore.UpsertChecklistAsync(item with { Status = next, UpdatedUtc = DateTimeOffset.UtcNow });
            await LoadWorkspaceAsync();
        }
    }

    private async void FeedbackButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not SearchResult result) { StatusText.Text = "请先选中需要反馈的结果。"; return; }
        await _workspaceStore.AddFeedbackAsync(new WorkspaceFeedback(EvidenceCitationId.Create(result), "需复核", FeedbackTextBox.Text.Trim(), DateTimeOffset.UtcNow));
        FeedbackTextBox.Clear();
        StatusText.Text = "反馈已保存到本机，不会改动原始规范或证据状态。";
    }

    private async void ExportReportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Filter = "PDF 报告 (*.pdf)|*.pdf|网页/Word 报告 (*.html)|*.html", FileName = $"结构规范核查报告-{DateTime.Now:yyyyMMddHHmm}" };
        if (dialog.ShowDialog(this) != true) return;
        var html = BuildReportHtml();
        if (dialog.FilterIndex == 2)
        {
            await File.WriteAllTextAsync(dialog.FileName, html, new System.Text.UTF8Encoding(false));
            StatusText.Text = "报告已导出为 HTML；可直接由 Word 打开。";
            return;
        }
        var previous = Reader.Source;
        try
        {
            StatusText.Text = "正在生成 PDF 报告…";
            var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnCompleted(object? _, CoreWebView2NavigationCompletedEventArgs args) => loaded.TrySetResult();
            Reader.NavigationCompleted += OnCompleted;
            Reader.CoreWebView2.NavigateToString(html);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Reader.NavigationCompleted -= OnCompleted;
            var success = await Reader.CoreWebView2.PrintToPdfAsync(dialog.FileName, null);
            StatusText.Text = success ? "PDF 报告已导出。" : "PDF 生成未完成；请改用 HTML 报告。";
        }
        finally
        {
            if (previous is not null) Reader.Source = previous;
        }
    }

    private static string DescribeIntent(QueryIntent intent) => intent switch
    {
        QueryIntent.ExactClause => "精确条文",
        QueryIntent.NumericValue => "数值查询",
        QueryIntent.ConstructionSummary => "构造汇总",
        QueryIntent.Formula => "公式查询",
        QueryIntent.Comparison => "对比查询",
        QueryIntent.Checklist => "核查清单",
        _ => "通用规范问题"
    };

    private async Task PopulateEvidencePreviewAsync(SearchResult result)
    {
        if (result.ContentKind == "Table")
        {
            EvidencePreviewExpander.IsExpanded = true;
            TablePreviewGrid.ItemsSource = MarkdownTableParser.Parse(result.Body);
            FormulaVariablesText.Text = "该证据为表格；可按列查看、排序或复制单元格。";
        }
        else if (result.ContentKind is "Formula" or "Figure")
        {
            EvidencePreviewExpander.IsExpanded = true;
            TablePreviewGrid.ItemsSource = null;
            var variables = SearchExperienceService.ExtractLatexVariables(result.Body);
            IReadOnlyList<SearchResult> contexts = _database is null
                ? []
                : await _database.GetSourceClauseContextAsync(result.SourcePath, 4);
            var units = System.Text.RegularExpressions.Regex
                .Matches(string.Join(" ", contexts.Select(item => item.Body)),
                    @"(?:kN|N|MPa|Pa|mm|cm|m)(?:[/·][A-Za-z0-9²³^]+)?",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                .Select(match => match.Value)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(12)
                .ToList();
            var applicability = contexts.Count == 0
                ? "同页未识别到可直接关联的适用条文，请定位原图核对上下文。"
                : string.Join("\n", contexts.Take(3).Select(item =>
                    $"{item.ClauseNo}：{(item.Body.Length > 180 ? item.Body[..180] + "…" : item.Body)}"));
            await EnsureFormulaPreviewAsync();
            FormulaPreview.CoreWebView2?.NavigateToString(BuildFormulaHtml(result.Body));
            FormulaVariablesText.Text =
                $"公式卡片：{result.DisplayTitle}\n" +
                $"规范：{result.StandardName}\n" +
                $"原文位置：{result.SourcePath}#{result.Anchor}\n\n" +
                $"LaTeX：{result.Body}\n\n" +
                $"变量/符号：{(variables.Count == 0 ? "未自动提取" : string.Join("、", variables))}\n" +
                $"可能单位：{(units.Count == 0 ? "需结合符号表确认" : string.Join("、", units))}\n\n" +
                $"适用条文/使用条件：\n{applicability}\n\n" +
                "变量含义、取值来源、单位和不适用条件必须以同页条文、符号表及关联表格为准。";
        }
        else
        {
            TablePreviewGrid.ItemsSource = null;
            FormulaVariablesText.Text = "选择表格或公式证据后，这里显示可复制的结构化内容。";
        }
    }

    private async Task EnsureFormulaPreviewAsync()
    {
        if (_formulaPreviewInitialized) return;
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
        _webViewEnvironment ??= await CoreWebView2Environment.CreateAsync(
            userDataFolder: Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "StructSpecAssistant",
                "WebView2"));
        await FormulaPreview.EnsureCoreWebView2Async(_webViewEnvironment);
        var formulaRoot = Path.Combine(AppContext.BaseDirectory, "formula-renderer");
        FormulaPreview.CoreWebView2.SetVirtualHostNameToFolderMapping(
            "formula.local", formulaRoot, CoreWebView2HostResourceAccessKind.DenyCors);
        FormulaPreview.CoreWebView2.NavigationStarting += (_, args) =>
        {
            if (!args.Uri.StartsWith("https://formula.local/", StringComparison.OrdinalIgnoreCase)) args.Cancel = true;
        };
        _formulaPreviewInitialized = true;
    }

    private string WithProjectConditions(string question) => string.IsNullOrWhiteSpace(ProjectConditionsBox.Text)
        ? question.Trim()
        : $"{question.Trim()}\n项目已知条件：{ProjectConditionsBox.Text.Trim()}";

    private static string BuildComparison(SearchResult left, SearchResult right) =>
        $"对比 A：{left.DocumentName} · {left.ClauseNo}\n{left.Body}\n\n对比 B：{right.DocumentName} · {right.ClauseNo}\n{right.Body}\n\n请核对规范版本、适用条件、单位及构件范围；不同来源不自动视为冲突。";

    private string BuildReportHtml()
    {
        static string E(string text) => System.Net.WebUtility.HtmlEncode(text);
        var citations = string.Join("", _answerCitations.Select(item => $"<li><b>{E(item.Title)}</b><br/><small>{E(item.Location)}</small><pre>{E(item.ParsedContent)}</pre></li>"));
        var facts = string.Join("", _answerFacts.Select(item => $"<tr><td>{E(item.Label)}</td><td>{E(item.Value)}</td><td>{E(item.Unit ?? string.Empty)}</td><td>{E(item.Conditions ?? string.Empty)}</td></tr>"));
        var points = string.Join("", _answerPoints.Select(item =>
            $"<tr><td>{E(item.Label)}</td><td>{E(item.Text)}</td><td>{E(item.SupportStatus)}</td><td>{E(string.Join("；", item.Citations.Select(citation => citation.Title)))}</td></tr>"));
        var formulas = string.Join("", _answerFormulas.Select(item =>
            $"<tr><td>{E(item.Title)}</td><td><code>{E(item.Latex)}</code></td><td>{E(item.Variables ?? string.Empty)}</td><td>{E(item.Conditions ?? string.Empty)}</td></tr>"));
        var checklist = string.Join("", _answerChecklist.Select(item =>
            $"<tr><td>{E(item.Item)}</td><td>{E(item.Requirement)}</td><td>{E(item.Conditions ?? string.Empty)}</td><td>{E(item.Status)}</td></tr>"));
        return $"<!doctype html><html lang='zh-CN'><meta charset='utf-8'><title>结构规范核查报告</title><style>body{{font-family:'Microsoft YaHei',sans-serif;max-width:1000px;margin:36px auto;line-height:1.6}}pre{{white-space:pre-wrap;background:#f6f8fb;padding:10px}}table{{border-collapse:collapse;width:100%;margin-bottom:18px}}td,th{{border:1px solid #ccd5df;padding:7px;text-align:left;vertical-align:top}}h2{{margin-top:28px}}code{{white-space:pre-wrap}}</style><h1>{E(AnswerTitle.Text)}</h1><p><b>问题：</b>{E(QuestionBox.Text)}</p><h2>总体结论</h2><pre>{E(AnswerBox.Text)}</pre><h2>计算书式要点</h2><table><tr><th>设计分支</th><th>结论</th><th>证据状态</th><th>规范依据</th></tr>{points}</table><h2>公式与变量</h2><table><tr><th>验算</th><th>公式</th><th>变量</th><th>适用条件</th></tr>{formulas}</table><h2>一页速查清单</h2><table><tr><th>项目</th><th>要求 / 公式</th><th>条件</th><th>状态</th></tr>{checklist}</table><h2>结构化数值</h2><table><tr><th>项目</th><th>值</th><th>单位</th><th>条件</th></tr>{facts}</table><h2>可核验引用</h2><ol>{citations}</ol></html>";
    }

    private static string BuildFormulaHtml(string latex)
    {
        var encoded = System.Text.Json.JsonSerializer.Serialize(latex);
        return $"<!doctype html><html><head><meta charset='utf-8'><link rel='stylesheet' href='https://formula.local/katex.min.css'><script src='https://formula.local/katex.min.js'></script><style>body{{margin:10px;font-family:'Microsoft YaHei',sans-serif;color:#162534}}#formula{{overflow:auto}}</style></head><body><div id='formula'></div><script>try{{katex.render({encoded},document.getElementById('formula'),{{throwOnError:false,displayMode:true,strict:'ignore'}});}}catch(e){{document.getElementById('formula').textContent={encoded};}}</script></body></html>";
    }

    private async void SaveApiSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var protocol = GetSelectedProtocol();
            await _aiProfileStore.SaveAsync(new SavedAiProfile(protocol, EndpointBox.Text.Trim(), ModelBox.Text.Trim(), ApiKeyBox.Password));
            StatusText.Text = "API 配置已使用当前 Windows 用户凭据加密保存。";
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, exception.Message, "无法保存 API 配置", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void SavePromptAppendixButton_Click(object sender, RoutedEventArgs e)
    {
        await _workspaceStore.SaveSettingValueAsync(PromptAppendixSettingKey, PromptAppendixBox.Text);
        await _workspaceStore.SaveSettingValueAsync(PromptTemplateSettingKey, PromptTemplateBox.Text);
        StatusText.Text = "调试提示词与完整模板已保存；下一次 AI 请求会按当前开关生效。";
    }

    private async void ResetPromptAppendixButton_Click(object sender, RoutedEventArgs e)
    {
        PromptAppendixBox.Text = string.Empty;
        PromptTemplateBox.Text = AiProtocolClient.DefaultEditablePromptTemplate;
        await _workspaceStore.SaveSettingValueAsync(PromptAppendixSettingKey, string.Empty);
        await _workspaceStore.SaveSettingValueAsync(PromptTemplateSettingKey, PromptTemplateBox.Text);
        StatusText.Text = "已恢复默认模板；下一次 AI 请求会使用内置等价模板。";
    }

    private async void TestApiButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ApiKeyBox.Password))
        {
            ApiTestStatusText.Text = "测试失败：请先填写 API Key。";
            return;
        }
        if (!Uri.TryCreate(EndpointBox.Text.Trim(), UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme is not ("http" or "https"))
        {
            ApiTestStatusText.Text = "测试失败：API 地址必须是完整的 http/https 地址。";
            return;
        }
        if (string.IsNullOrWhiteSpace(ModelBox.Text))
        {
            ApiTestStatusText.Text = "测试失败：请填写模型名称。";
            return;
        }

        TestApiButton.IsEnabled = false;
        TestApiButton.Content = "测试中…";
        ApiTestStatusText.Text = "正在验证鉴权、模型、协议响应和引用格式…";
        try
        {
            var profile = new AiProviderProfile(
                "连通性测试",
                GetSelectedProtocol(),
                endpoint,
                ModelBox.Text.Trim(),
                "memory-only");
            var evidence = new EvidenceSnippet(
                "health-check",
                "TEST",
                "本地连通性测试",
                "local/health-check",
                "health-check",
                "API 连接测试通过。");
            var answer = await new AiProtocolClient(App.SharedHttpClient).AskAsync(
                profile,
                ApiKeyBox.Password,
                new GroundedAnswerRequest("仅依据证据确认 API 连接测试结果。", [evidence]));
            ApiTestStatusText.Text = string.IsNullOrWhiteSpace(answer.Conclusion)
                ? "API 已响应，但没有返回有效结论。"
                : "测试成功：地址、鉴权、模型、协议响应和结构化格式均可用。";
        }
        catch (Exception exception)
        {
            ApiTestStatusText.Text = $"测试失败：{exception.Message}";
        }
        finally
        {
            TestApiButton.Content = "测试 API";
            TestApiButton.IsEnabled = true;
        }
    }

    private async void OpenLibraryButton_Click(object sender, RoutedEventArgs e)
    {
        await RefreshStatusAsync($"规范库位置：{_libraryPath}");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = _libraryPath, UseShellExecute = true });
    }

    private async Task RefreshStatusAsync(string? prefix = null)
    {
        if (_database is null) return;
        var (pages, clauses) = await _database.GetStatisticsAsync();
        var evidence = await _database.GetEvidenceQueueSummaryAsync();
        var total = Math.Max(1, evidence.UniqueArtifacts);
        EvidenceProgressBar.Maximum = total;
        EvidenceProgressBar.Value = evidence.UniqueArtifacts == 0 && IsReadyLibrary(_libraryPath)
            ? total
            : Math.Min(total, evidence.Completed);
        EvidenceProgressText.Text = evidence.UniqueArtifacts == 0 && IsReadyLibrary(_libraryPath)
            ? "V2 表格、公式与原图定位已离线编译进规范库；软件运行时不调用云端图片识别。"
            : evidence.UniqueArtifacts == 0
            ? "尚未建立图片证据队列。导入完成后会按图片哈希去重。"
            : $"唯一图片 {evidence.UniqueArtifacts}；已可靠写回 {evidence.Completed}；待本地识别 {evidence.Pending}；运行中 {evidence.Running}；待 Codex 复核 {evidence.NeedsCodexReview}；缺失源文件 {evidence.MissingSource}。";
        StatusText.Text = prefix ?? (clauses == 0 ? "尚未导入规范 CHM。" : $"本地规范库：{pages} 页，{clauses} 条文。") ;
    }

    private async void RefreshEvidenceButton_Click(object sender, RoutedEventArgs e) => await RefreshStatusAsync();

    private static bool IsReadyLibrary(string libraryPath)
    {
        var manifestPath = Path.Combine(libraryPath, "manifest.json");
        if (!File.Exists(manifestPath) || !File.Exists(Path.Combine(libraryPath, "library.sqlite"))) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
            return document.RootElement.TryGetProperty("state", out var state)
                && string.Equals(state.GetString(), "ready", StringComparison.OrdinalIgnoreCase);
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    private async Task LoadAiSettingsAsync()
    {
        try
        {
            var saved = await _aiProfileStore.LoadAsync();
            if (saved is null) return;
            EndpointBox.Text = saved.Endpoint;
            ModelBox.Text = saved.Model;
            ApiKeyBox.Password = saved.ApiKey;
            foreach (var item in ProtocolBox.Items.OfType<ComboBoxItem>())
            {
                if (Enum.Parse<AiProtocol>(item.Tag.ToString()!) == saved.Protocol)
                {
                    ProtocolBox.SelectedItem = item;
                    break;
                }
            }
        }
        catch (InvalidDataException exception)
        {
            StatusText.Text = exception.Message;
        }
    }

    private AiProtocol GetSelectedProtocol() => Enum.Parse<AiProtocol>(((ComboBoxItem)ProtocolBox.SelectedItem).Tag.ToString()!);

    private AiAnswerMode GetSelectedAnswerMode() =>
        AiAnswerModeBox.SelectedItem is ComboBoxItem { Tag: not null } item &&
        Enum.TryParse<AiAnswerMode>(item.Tag.ToString(), out var mode)
            ? mode
            : AiAnswerMode.Quick;

    // Missing conditions are now passed to the grounded-answer prompt as explicit
    // constraints. They should guide the answer, never prevent a useful first reply.
    private static bool ShouldPauseForMissingProjectConditions() => false;

    private static string CompactEvidence(string body, int maximumLength)
    {
        var normalized = string.Join("\n", body.Split('\n').Select(line => line.TrimEnd())).Trim();
        if (normalized.Length <= maximumLength) return normalized;
        var lead = normalized[..Math.Min(maximumLength - 90, normalized.Length)];
        var tail = normalized[^Math.Min(70, normalized.Length)..];
        return $"{lead}\n…（本地原文已压缩；完整内容可由引用打开）…\n{tail}";
    }

    private sealed record ReaderPositionMessage(
        string Type,
        string Source,
        int Position,
        int Total,
        string? Anchor);

    /// <summary>持久化渲染器与宿主间的 WebMessage 协议消息（类型化反序列化）。</summary>
    private sealed record DirectChatRendererMessage(
        string? Type,
        long? AnswerId,
        long? Version,
        string? Html,
        string? Text,
        string? Message);

    private sealed class StandardListEntry(
        StandardDocument document,
        bool isSelected,
        bool isPinned,
        int customOrder,
        int useCount,
        DateTimeOffset? lastUsedUtc,
        int recommendedRank) : INotifyPropertyChanged
    {
        private bool _isSelected = isSelected;
        private bool _isPinned = isPinned;
        private int _customOrder = customOrder;

        public StandardDocument Document { get; } = document;
        public int UseCount { get; set; } = useCount;
        public DateTimeOffset? LastUsedUtc { get; set; } = lastUsedUtc;
        public int RecommendedRank { get; } = recommendedRank;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
            }
        }

        public bool IsPinned
        {
            get => _isPinned;
            set
            {
                if (_isPinned == value) return;
                _isPinned = value;
                PropertyChanged?.Invoke(this, new(nameof(IsPinned)));
                PropertyChanged?.Invoke(this, new(nameof(PinVisibility)));
            }
        }

        public int CustomOrder
        {
            get => _customOrder;
            set
            {
                if (_customOrder == value) return;
                _customOrder = value;
                PropertyChanged?.Invoke(this, new(nameof(CustomOrder)));
            }
        }

        public Visibility PinVisibility => IsPinned ? Visibility.Visible : Visibility.Collapsed;
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private sealed class StandardEntryComparer(StandardSortMode mode) : System.Collections.IComparer
    {
        public int Compare(object? x, object? y)
        {
            if (x is not StandardListEntry left || y is not StandardListEntry right) return 0;
            var pin = right.IsPinned.CompareTo(left.IsPinned);
            if (pin != 0) return pin;
            var result = mode switch
            {
                StandardSortMode.RecentlyUsed =>
                    Nullable.Compare(right.LastUsedUtc, left.LastUsedUtc),
                StandardSortMode.FrequentlyUsed =>
                    right.UseCount.CompareTo(left.UseCount),
                StandardSortMode.Name =>
                    StringComparer.CurrentCultureIgnoreCase.Compare(left.Document.Name, right.Document.Name),
                StandardSortMode.Custom =>
                    left.CustomOrder.CompareTo(right.CustomOrder),
                _ => left.RecommendedRank.CompareTo(right.RecommendedRank)
            };
            return result != 0
                ? result
                : StringComparer.CurrentCultureIgnoreCase.Compare(left.Document.Name, right.Document.Name);
        }
    }

    private sealed record AnswerPointCard(
        string Label,
        string Text,
        string SupportStatus,
        IReadOnlyList<AnswerCitationCard> Citations);

    private sealed record AnswerCitationCard(
        string Title,
        string Location,
        string ParsedContentLabel,
        string ParsedContent,
        string SourcePath,
        string Anchor)
    {
        public static AnswerCitationCard From(SearchResult result, bool outsideSelectedScope = false)
        {
            var contentLabel = result.ContentKind switch
            {
                "Table" => "查看解析表格（Markdown）",
                "Formula" => "查看解析公式（LaTeX）",
                "Figure" => "查看解析公式（LaTeX）",
                _ => "查看引用条文"
            };
            return new(
                $"{result.StandardName} · {result.ClauseNo}",
                $"{(outsideSelectedScope ? "勾选范围外补充 · " : string.Empty)}{result.SourcePath}#{result.Anchor}",
                contentLabel,
                result.Body,
                result.SourcePath,
                result.Anchor);
        }
    }

    private sealed record DirectChatRefCard(
        string DisplayText,
        string LocationText,
        string StateLabel,
        string SourcePath,
        string Anchor,
        bool Navigable)
    {
        public static DirectChatRefCard From(CitationResolution resolution)
        {
            var source = resolution.SourcePath ?? string.Empty;
            var clause = resolution.Ref.ClauseNo ?? string.Empty;
            var standard = resolution.Ref.StandardName ?? resolution.Ref.StandardCode ?? "规范";
            var sub = string.IsNullOrWhiteSpace(resolution.Ref.SubItem) ? string.Empty : $"第 {resolution.Ref.SubItem} 款";
            // 整节/范围以自然文字显示，并带实际命中数量；旧单条格式保持不变。
            string location;
            string? hitSuffix = null;
            switch (resolution.Ref.Granularity)
            {
                case CitationGranularity.WholeSection:
                    location = $"第 {clause} 节";
                    if (resolution.Candidates.Count > 0) hitSuffix = $"（共 {resolution.Candidates.Count} 条）";
                    break;
                case CitationGranularity.ClauseRange:
                    location = $"第 {FormatCitationRange(clause)} 条";
                    if (resolution.Candidates.Count > 0) hitSuffix = $"（共 {resolution.Candidates.Count} 条）";
                    break;
                default:
                    location = clause;
                    break;
            }
            var display = $"{standard} · {location}{hitSuffix} {sub}".Trim();
            var navigable = resolution.State == CitationState.Resolved && !string.IsNullOrWhiteSpace(source) && !string.IsNullOrWhiteSpace(resolution.Anchor);
            var locationText = navigable
                ? $"{source}#{resolution.Anchor}"
                : resolution.Candidates.Count > 0
                    ? $"候选 {resolution.Candidates.Count} 条（{string.Join("、", resolution.Candidates.Take(3).Select(candidate => $"{candidate.StandardName} {candidate.ClauseNo}"))}）"
                    : "本地库中未找到可精确定位的候选，需人工核实。";
            return new(
                display,
                locationText,
                resolution.StateLabel,
                navigable ? source : string.Empty,
                navigable ? resolution.Anchor ?? string.Empty : string.Empty,
                navigable);
        }

        private static string FormatCitationRange(string clause) => clause
            .Replace("-", "～", StringComparison.Ordinal);
    }
}
