using Microsoft.Data.Sqlite;
using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class V2EvidenceStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "StructSpecAssistant.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Diagram_never_becomes_ai_evidence()
    {
        var store = await CreateStoreAsync();
        var hash = new string('a', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Generic, "C:\\images\\detail.gif");
        await store.AttachReferenceAsync(hash, "GB50000", "content/a.html", "figure-1", "构造示意图");
        await store.ClassifyAsync(hash, EvidenceKindV2.Diagram);

        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.Diagrams);
        Assert.Equal(0, summary.PendingLocal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.VerifyAsync(hash, "Codex"));
    }

    [Fact]
    public async Task Only_candidate_with_matching_payload_can_be_verified()
    {
        var store = await CreateStoreAsync();
        var hash = new string('b', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Table, "C:\\images\\table.png");
        await store.ClassifyAsync(hash, EvidenceKindV2.Table);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.VerifyAsync(hash, "Codex"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MarkLocalCandidateAsync(hash, "no-lease", "| A | B |\n|---|---|", null, 0.99, "test"));

        var lease = await store.ClaimNextLocalAsync("worker-1", TimeSpan.FromMinutes(5));
        Assert.NotNull(lease);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.MarkLocalCandidateAsync(hash, lease!.LeaseToken, null, "x+y", 0.99, "test"));
        await store.MarkLocalCandidateAsync(hash, lease.LeaseToken, "| A | B |\n|---|---|\n| 1 | 2 |", null, 0.99, "test");
        await store.VerifyAsync(hash, "Codex");

        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.Verified);
        Assert.Equal(0, summary.PendingLocal);
    }

    [Fact]
    public async Task Missing_source_and_generic_image_never_enter_local_ocr_queue()
    {
        var store = await CreateStoreAsync();
        await store.RegisterMissingSourceAsync("GB50000", "content/a.html", "figure-1", EvidenceKindV2.Table, "missing.png", "table caption");
        var genericHash = new string('c', 64);
        await store.DiscoverAsync(genericHash, EvidenceKindV2.Generic, "C:\\images\\photo.png");
        await store.ClassifyAsync(genericHash, EvidenceKindV2.Generic);

        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.MissingSource);
        Assert.Equal(1, summary.PendingReview);
        Assert.Equal(0, summary.PendingLocal);
        Assert.Null(await store.ClaimNextLocalAsync("worker", TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task Repeated_discovery_is_idempotent_for_resumable_imports()
    {
        var store = await CreateStoreAsync();
        var hash = new string('d', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Formula, "C:\\images\\formula.png");
        await store.AttachReferenceAsync(hash, "GB50000", "content/a.html", "figure-1", null);
        await store.ClassifyAsync(hash, EvidenceKindV2.Formula);

        await store.DiscoverAsync(hash, EvidenceKindV2.Formula, "C:\\images\\formula.png");
        await store.AttachReferenceAsync(hash, "GB50000", "content/a.html", "figure-1", null);
        await store.ClassifyAsync(hash, EvidenceKindV2.Formula);

        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.Artifacts);
        Assert.Equal(1, summary.PendingLocal);
    }

    [Fact]
    public async Task Conflicting_automatic_classifications_are_routed_to_review()
    {
        var store = await CreateStoreAsync();
        var hash = new string('9', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Table, "C:\\images\\shared.png");
        await store.ClassifyOrFlagConflictAsync(hash, EvidenceKindV2.Table);
        await store.ClassifyOrFlagConflictAsync(hash, EvidenceKindV2.Diagram);

        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.PendingReview);
        Assert.Equal(0, summary.PendingLocal);
        Assert.Equal(0, summary.Diagrams);
    }

    [Fact]
    public async Task Failed_local_run_moves_to_review_without_publishing_content()
    {
        var store = await CreateStoreAsync();
        var hash = new string('e', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Formula, "C:\\images\\formula.png");
        await store.ClassifyAsync(hash, EvidenceKindV2.Formula);
        var lease = await store.ClaimNextLocalAsync("worker", TimeSpan.FromMinutes(5));

        await store.SendLocalRunToReviewAsync(hash, lease!.LeaseToken, "Worker timeout");

        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.PendingReview);
        Assert.Equal(0, summary.PendingLocal);
        Assert.Equal(0, summary.Verified);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.VerifyAsync(hash, "Codex"));
    }

    [Fact]
    public async Task Low_confidence_local_output_is_preserved_only_as_review_draft()
    {
        var store = await CreateStoreAsync();
        var hash = new string('6', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Table, "C:\\images\\table.png");
        await store.ClassifyAsync(hash, EvidenceKindV2.Table);
        var localLease = await store.ClaimNextLocalAsync("worker", TimeSpan.FromMinutes(5));

        await store.SendLocalRunToReviewAsync(
            hash,
            localLease!.LeaseToken,
            "Low confidence",
            "| draft | value |\n|---|---|\n| a | 1 |",
            draftHtml: "<table><tr><td>draft</td><td>value</td></tr></table>",
            draftConfidence: 0.72);

        var queuedSummary = await store.GetSummaryAsync();
        Assert.Equal(0, queuedSummary.Verified);
        Assert.Equal(1, queuedSummary.PendingReview);

        var reviewLease = await store.ClaimNextReviewAsync("codex", TimeSpan.FromMinutes(5));
        Assert.NotNull(reviewLease);
        Assert.Equal("| draft | value |\n|---|---|\n| a | 1 |", reviewLease!.DraftMarkdown);
        Assert.Contains("<table>", reviewLease.DraftHtml);
        Assert.Equal(0.72, reviewLease.DraftConfidence);
        Assert.Equal("Low confidence", reviewLease.LastError);

    }

    [Fact]
    public async Task Review_can_publish_matching_table_or_classify_generic_as_diagram()
    {
        var store = await CreateStoreAsync();
        var tableHash = new string('f', 64);
        await store.DiscoverAsync(tableHash, EvidenceKindV2.Table, "C:\\images\\table.png");
        await store.ClassifyAsync(tableHash, EvidenceKindV2.Table);
        var localLease = await store.ClaimNextLocalAsync("worker", TimeSpan.FromMinutes(5));
        await store.SendLocalRunToReviewAsync(tableHash, localLease!.LeaseToken, "Low confidence");
        var tableReview = await store.ClaimNextReviewAsync("codex", TimeSpan.FromMinutes(5));
        await store.VerifyReviewAsync(tableHash, tableReview!.LeaseToken, "Codex", "| A | B |\n|---|---|\n| 1 | 2 |", null);

        var imageHash = new string('1', 64);
        await store.DiscoverAsync(imageHash, EvidenceKindV2.Generic, "C:\\images\\detail.png");
        await store.ClassifyAsync(imageHash, EvidenceKindV2.Generic);
        var imageReview = await store.ClaimNextReviewAsync("codex", TimeSpan.FromMinutes(5));
        await store.ClassifyReviewAsDiagramAsync(imageHash, imageReview!.LeaseToken, "Codex", "Construction detail diagram");

        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.Verified);
        Assert.Equal(1, summary.Diagrams);
        Assert.Equal(0, summary.PendingReview);
    }

    [Fact]
    public async Task Interrupted_review_lease_can_be_released_without_changing_evidence()
    {
        var store = await CreateStoreAsync();
        var hash = new string('2', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Generic, "C:\\images\\detail.png");
        await store.ClassifyAsync(hash, EvidenceKindV2.Generic);
        var lease = await store.ClaimNextReviewAsync("codex", TimeSpan.FromMinutes(5));

        await store.ReleaseReviewLeaseAsync(hash, lease!.LeaseToken);

        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.PendingReview);
        Assert.Equal(0, summary.Verified);
        Assert.Equal(0, summary.Diagrams);
    }

    [Fact]
    public async Task Uncertain_generic_review_gets_one_second_pass_then_becomes_human_review()
    {
        var store = await CreateStoreAsync();
        var hash = new string('5', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Generic, "C:\\images\\uncertain.png");
        await store.ClassifyAsync(hash, EvidenceKindV2.Generic);

        var first = await store.ClaimNextReviewAsync("gpt", TimeSpan.FromMinutes(5), EvidenceKindV2.Generic);
        Assert.Equal(1, first!.ReviewAttempt);
        var firstDisposition = await store.DeferGenericReviewAsync(hash, first.LeaseToken, "gpt", "Low confidence");
        Assert.Equal(GenericReviewDisposition.SecondPassQueued, firstDisposition);
        Assert.Equal(1, (await store.GetSummaryAsync()).PendingReview);

        var second = await store.ClaimNextReviewAsync("gpt", TimeSpan.FromMinutes(5), EvidenceKindV2.Generic);
        Assert.Equal(2, second!.ReviewAttempt);
        var secondDisposition = await store.DeferGenericReviewAsync(hash, second.LeaseToken, "gpt", "Still uncertain");
        Assert.Equal(GenericReviewDisposition.NeedsHumanReview, secondDisposition);

        var summary = await store.GetSummaryAsync();
        Assert.Equal(0, summary.PendingReview);
        Assert.Equal(1, summary.HumanReviewRequired);
        Assert.Null(await store.ClaimNextReviewAsync("gpt", TimeSpan.FromMinutes(5), EvidenceKindV2.Generic));
    }

    [Fact]
    public async Task Interrupted_generic_review_recovery_retains_attempt_count()
    {
        var store = await CreateStoreAsync();
        var hash = new string('0', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Generic, "C:\\images\\interrupted.png");
        await store.ClassifyAsync(hash, EvidenceKindV2.Generic);
        var interrupted = await store.ClaimNextReviewAsync("gpt", TimeSpan.FromMinutes(5), EvidenceKindV2.Generic);
        Assert.Equal(1, interrupted!.ReviewAttempt);

        Assert.Equal(1, await store.RecoverInterruptedGenericReviewLeasesAsync());
        var resumed = await store.ClaimNextReviewAsync("gpt", TimeSpan.FromMinutes(5), EvidenceKindV2.Generic);
        Assert.Equal(2, resumed!.ReviewAttempt);
    }

    [Fact]
    public async Task Incremental_table_publish_does_not_clear_existing_verified_formula()
    {
        Directory.CreateDirectory(_root);
        var databasePath = Path.Combine(_root, "library.sqlite");
        var database = new LibraryDatabase(databasePath);
        await database.InitializeAsync();
        await database.ReplaceEvidenceAsync(
            "Doc",
            "V1",
            "content/formula.html",
            [],
            [new FigureRecord(FigureKind.Formula, "formula", "content/formula.html", "figure-1", "formula.png", null)]);
        var formula = new V2VerifiedEvidence(
            new string('a', 64),
            EvidenceKindV2.Formula,
            null,
            "x+y",
            [new V2EvidenceReference("Doc|V1", "content/formula.html", "figure-1", "formula")]);
        await database.PublishVerifiedEvidenceAsync([formula]);

        var table = new V2VerifiedEvidence(
            new string('b', 64),
            EvidenceKindV2.Table,
            "| A | B |\n|---|---|\n| 1 | 2 |",
            null,
            [new V2EvidenceReference("Doc|V1", "content/table.html", "figure-1", "table")]);
        await database.PublishVerifiedEvidenceAsync([table], replaceAllFormulaEvidence: false);

        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        var command = connection.CreateCommand();
        command.CommandText = "SELECT Latex FROM Figures WHERE SourcePath='content/formula.html' AND Anchor='figure-1'";
        Assert.Equal("x+y", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Table_reviews_can_be_requeued_without_touching_formula_reviews()
    {
        var store = await CreateStoreAsync();
        var tableHash = new string('3', 64);
        var formulaHash = new string('4', 64);
        await store.DiscoverAsync(tableHash, EvidenceKindV2.Table, "C:\\images\\table.png");
        await store.ClassifyAsync(tableHash, EvidenceKindV2.Table);
        var tableLease = await store.ClaimNextLocalAsync("worker", TimeSpan.FromMinutes(5));
        await store.SendLocalRunToReviewAsync(tableHash, tableLease!.LeaseToken, "Low confidence", "| a | b |\n|---|---|\n| 1 | 2 |");
        await store.DiscoverAsync(formulaHash, EvidenceKindV2.Formula, "C:\\images\\formula.png");
        await store.ClassifyAsync(formulaHash, EvidenceKindV2.Formula);
        var formulaLease = await store.ClaimNextLocalAsync("worker", TimeSpan.FromMinutes(5));
        await store.SendLocalRunToReviewAsync(formulaHash, formulaLease!.LeaseToken, "Low confidence", draftLatex: "x+y");

        Assert.Equal(1, await store.RequeuePendingReviewTablesAsync());

        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.PendingLocal);
        Assert.Equal(1, summary.PendingReview);
        var localLease = await store.ClaimNextLocalAsync("worker-2", TimeSpan.FromMinutes(5));
        Assert.Equal(tableHash, localLease!.ContentHash);
    }

    [Fact]
    public async Task Positive_local_layout_gate_routes_generic_only_to_unverified_table_ocr()
    {
        var store = await CreateStoreAsync();
        var hash = new string('7', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Generic, "C:\\images\\uncaptioned-grid.png");
        await store.ClassifyAsync(hash, EvidenceKindV2.Generic);

        var item = Assert.Single(await store.GetPendingGenericReviewAsync(10));
        Assert.Equal(hash, item.ContentHash);
        await store.QueueGenericAsLocalTableAsync(hash, 0.88);

        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.PendingLocal);
        Assert.Equal(0, summary.PendingReview);
        Assert.Equal(0, summary.Verified);
    }

    [Fact]
    public async Task Generic_layout_triage_checkpoint_keeps_non_tables_reviewable_without_rescanning()
    {
        var store = await CreateStoreAsync();
        var hash = new string('8', 64);
        await store.DiscoverAsync(hash, EvidenceKindV2.Generic, "C:\\images\\detail.png");
        await store.ClassifyAsync(hash, EvidenceKindV2.Generic);

        await store.MarkGenericTriageCompleteAsync(hash);

        Assert.Empty(await store.GetPendingGenericReviewAsync(10));
        var summary = await store.GetSummaryAsync();
        Assert.Equal(1, summary.PendingReview);
        Assert.Equal(0, summary.Verified);
    }

    private async Task<V2EvidenceStore> CreateStoreAsync()
    {
        Directory.CreateDirectory(_root);
        var store = new V2EvidenceStore(Path.Combine(_root, "v2.sqlite"));
        await store.InitializeAsync();
        return store;
    }

    public void Dispose()
    {
        // Microsoft.Data.Sqlite pools connections by default; release the temp database
        // before xUnit removes the whole test directory on Windows.
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}

public sealed class ClauseParserTests
{
    [Fact]
    public void Consecutive_paragraphs_are_retained_by_their_clause()
    {
        const string html = """
            <div><p>5.1.1 First requirement</p><p>Continuation paragraph.</p><p>Second continuation.</p><p>5.1.2 Next requirement</p><p>Next continuation.</p></div>
            """;

        var (_, clauses) = ClauseParser.Parse(html);

        Assert.Collection(clauses,
            first =>
            {
                Assert.Equal("5.1.1", first.ClauseNo);
                Assert.Equal("5.1.1 First requirement\nContinuation paragraph.\nSecond continuation.", first.Body);
            },
            second => Assert.Equal("5.1.2 Next requirement\nNext continuation.", second.Body));
    }

    [Fact]
    public void Outer_div_is_not_emitted_as_a_pseudo_clause()
    {
        const string html = "<div><p>3.2.1 Alpha</p><p>3.2.2 Beta</p></div>";

        var (_, clauses) = ClauseParser.Parse(html);

        Assert.Equal(["3.2.1", "3.2.2"], clauses.Select(item => item.ClauseNo));
        Assert.Equal("3.2.1 Alpha", clauses[0].Body);
        Assert.Equal("3.2.2 Beta", clauses[1].Body);
    }

    [Fact]
    public void Fullwidth_dots_in_real_chinese_clause_numbers_are_recognized()
    {
        const string html = "<div><p>3．2．1 全角编号条文。</p><p>续写内容。</p><p>3．2．2 下一条。</p></div>";

        var (_, clauses) = ClauseParser.Parse(html);

        Assert.Equal(2, clauses.Count);
        Assert.Equal("3．2．1", clauses[0].ClauseNo);
        Assert.Equal("3．2．1 全角编号条文。\n续写内容。", clauses[0].Body);
    }

    [Fact]
    public void Lettered_appendix_clauses_are_citable_but_appendix_sections_are_not()
    {
        const string html = "<p>A.1 Appendix section</p><p>A.1.1 First appendix clause</p><p>Continuation.</p><p>J．0．1 Fullwidth appendix clause</p>";

        var (parsedHtml, clauses) = ClauseParser.Parse(html);

        Assert.Equal(["A.1.1", "J．0．1"], clauses.Select(item => item.ClauseNo));
        Assert.Contains("id=\"clause-A-1-1\"", parsedHtml);
        Assert.Equal("A.1.1 First appendix clause\nContinuation.", clauses[0].Body);
    }

    [Fact]
    public void Letter_suffix_on_a_numeric_clause_is_retained()
    {
        var (_, clauses) = ClauseParser.Parse("<p>5.1.2A Special high-rise requirement.</p>");

        var clause = Assert.Single(clauses);
        Assert.Equal("5.1.2A", clause.ClauseNo);
        Assert.Equal("clause-5-1-2A", clause.Anchor);
    }

    [Fact]
    public void Plain_text_body_is_rebuilt_with_searchable_clause_anchors()
    {
        const string html = "<html><body>3．1 一般规定\r\n3．1．1 第一条。\r\n续写。\r\n3．1．2 第二条。</body></html>";

        var (parsedHtml, clauses) = ClauseParser.Parse(html);

        Assert.Equal(2, clauses.Count);
        Assert.Contains("id=\"clause-3-1-1\"", parsedHtml);
        Assert.Equal("3．1．1 第一条。\n续写。", clauses[0].Body);
    }

    [Fact]
    public void Grouped_and_ranged_commentary_clauses_are_recovered_without_inventing_numbers()
    {
        const string html = "<html><body>3．1 一般规定\r\n3．1．1、3．1．2 共同说明。\r\n3．2．1～3．2．8 范围说明。</body></html>";

        var (parsedHtml, clauses) = ClauseParser.Parse(html);

        Assert.Equal(["3．1．1、3．1．2", "3．2．1～3．2．8"], clauses.Select(item => item.ClauseNo));
        Assert.Contains("id=\"clause-3-1-1-3-1-2\"", parsedHtml);
        Assert.Contains("id=\"clause-3-2-1-3-2-8\"", parsedHtml);
    }

    [Fact]
    public void Clause_number_followed_immediately_by_chinese_text_is_recovered()
    {
        var (_, clauses) = ClauseParser.Parse("<html><body>B.0.1室外工程划分应符合规定。</body></html>");

        var clause = Assert.Single(clauses);
        Assert.Equal("B.0.1", clause.ClauseNo);
    }

    [Fact]
    public void Div_with_direct_clause_text_and_nested_image_div_is_not_dropped()
    {
        const string html = "<div class=\"b_con\">B.0.1 室外工程划分应符合规定。<div><img src=\"table.jpg\"></div></div>";

        var (parsedHtml, clauses) = ClauseParser.Parse(html);

        var clause = Assert.Single(clauses);
        Assert.Equal("B.0.1", clause.ClauseNo);
        Assert.Contains("id=\"clause-B-0-1\"", parsedHtml);
    }
}

public sealed class PageClassifierTests
{
    [Fact]
    public void Non_numbered_appendix_is_retained_as_supplementary_content()
    {
        var result = PageClassifier.Classify("<title>附录F 消波系统</title><body>附录F 消波系统 为方便设计保留本页资料。</body>", "fallback");

        Assert.Equal(PageKind.SupplementaryContent, result.Kind);
    }

    [Fact]
    public void Usage_notes_are_front_matter_not_parser_failures()
    {
        var result = PageClassifier.Classify("<title>本规范用词说明</title><body>本规范用词说明 为便于执行本规范条文。</body>", "fallback");

        Assert.Equal(PageKind.DocumentFrontMatter, result.Kind);
    }

    [Fact]
    public void Unparsed_clause_like_text_stays_in_parser_review()
    {
        var result = PageClassifier.Classify("<title>异常版式</title><body>异常版式 5．1．2A该条仍然没有可识别分隔符，但应继续复核。</body>", "fallback");

        Assert.Equal(PageKind.NeedsParserRule, result.Kind);
    }
}

public sealed class V2BuildManifestTests
{
    [Fact]
    public void Only_a_fully_resolved_evidence_ledger_can_be_published()
    {
        var blocked = V2BuildManifestWriter.Create("source.chm", contentComplete: true, 10, 8, new V2EvidenceSummary(4, 1, 1, 1, 0, 0, 0));
        var ready = V2BuildManifestWriter.Create("source.chm", contentComplete: true, 10, 8, new V2EvidenceSummary(4, 3, 0, 1, 0, 0, 0));
        var partial = V2BuildManifestWriter.Create("source.chm", contentComplete: false, 1, 1, new V2EvidenceSummary(0, 0, 0, 0, 0, 0, 0));

        Assert.Equal(V2BuildManifestWriter.AwaitingEvidence, blocked.State);
        Assert.Throws<InvalidOperationException>(() => V2BuildManifestWriter.EnsureReadyToPublish(blocked));
        Assert.Equal(V2BuildManifestWriter.Ready, ready.State);
        V2BuildManifestWriter.EnsureReadyToPublish(ready);
        Assert.Equal(V2BuildManifestWriter.Building, partial.State);
        Assert.Throws<InvalidOperationException>(() => V2BuildManifestWriter.EnsureReadyToPublish(partial));
    }
}

public sealed class EvidenceCitationIdTests
{
    [Fact]
    public void Same_database_id_in_different_content_kinds_cannot_collide()
    {
        var clause = new SearchResult(7, "GB50000", "5.1.1", "Clause text", "content/a.html", "clause-5-1-1", 1, "Clause");
        var table = new SearchResult(7, "GB50000", "table: load", "Table text", "content/a.html", "table-1", 1, "Table");

        Assert.NotEqual(EvidenceCitationId.Create(clause), EvidenceCitationId.Create(table));
    }
}
