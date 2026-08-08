using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using StructSpecAssistant.Core;
using Xunit;

namespace StructSpecAssistant.Core.Tests;

public sealed class AiProtocolClientTests
{
    [Fact]
    public void PlannerRejectsConclusionAndBoundsSuggestedQueries()
    {
        var route = new QuestionRoutePlan(QuestionRoute.Standard, 80, 1, 12, true, true);
        var plan = AiQuestionPlanParser.Parse("""
            {"route":"Deep","tasks":[{"id":"a","query":"梁 构造","priority":2},{"id":"b","query":"梁 抗震","priority":1}],"missingConditions":["抗震等级"]}
            """, route);
        Assert.Single(plan.Tasks);
        Assert.Equal("b", plan.Tasks[0].Id);
        Assert.Equal("抗震等级", Assert.Single(plan.MissingConditions));
        Assert.Throws<InvalidDataException>(() => AiQuestionPlanParser.Parse("{" + "\"conclusion\":\"x\"}", route));
    }
    [Fact]
    public async Task ConnectivityProbeValidatesProtocolAndGroundedJson()
    {
        var handler = new StubHandler("""
            {"choices":[{"message":{"content":"{\"conclusion\":\"API 连接测试通过。\",\"citationIds\":[\"health-check\"],\"conditions\":null,\"risks\":null,\"facts\":[],\"points\":[{\"text\":\"连接测试已通过。\",\"citationId\":\"health-check\"}]}"}}]}
            """);
        using var http = new HttpClient(handler);
        var client = new AiProtocolClient(http);
        var evidence = new EvidenceSnippet(
            "health-check", "TEST", "本地连通性测试",
            "local/health-check", "health-check", "API 连接测试通过。");

        var answer = await client.AskAsync(
            new("test", AiProtocol.OpenAiChatCompletions, new("https://example.test/v1/chat/completions"), "test-model", "memory-only"),
            "secret",
            new("仅确认连接。", [evidence]));

        Assert.Equal("API 连接测试通过。", answer.Conclusion);
        Assert.Equal(["health-check"], answer.CitationIds);
        Assert.Equal("Bearer", handler.AuthorizationScheme);
        Assert.Contains("test-model", handler.RequestBody, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidatorDropsFactWhoseValueOrUnitIsNotInCitedEvidence()
    {
        var evidence = new EvidenceSnippet("c1", "5.1.1", "荷载规范", "p", "a", "标准值 0.5 kN/m²。");
        var answer = GroundedAnswerValidator.ParseAndValidate("""
            {"conclusion":"结论","citationIds":["c1"],"points":[{"text":"按条文取值","citationId":"c1"}],
             "facts":[{"label":"正确","value":"0.5","unit":"kN/m²","citationId":"c1"},
                      {"label":"虚构","value":"9.9","unit":"kN/m²","citationId":"c1"}]}
            """, [evidence]);
        Assert.Single(answer.Facts!);
        Assert.Equal("正确", answer.Facts![0].Label);
    }

    [Fact]
    public void ValidatorKeepsDraftWhenProviderReturnsAnUnmatchedCitation()
    {
        var evidence = new EvidenceSnippet("c1", "5.1.1", "荷载规范", "p", "a", "标准值 0.5 kN/m²。");
        var answer = GroundedAnswerValidator.ParseAndValidate("""
            {"conclusion":"先展示，再核对。","citationIds":["c1","provider-format-3.3.3"],
             "points":[{"text":"已匹配要点。","citationId":"c1"},
                       {"text":"待核对要点。","citationId":"provider-format-3.3.3"}]}
            """, [evidence]);

        Assert.Equal(["c1"], answer.CitationIds);
        Assert.Equal(["provider-format-3.3.3"], answer.UnmatchedCitationIds);
        Assert.Equal(2, answer.Points!.Count);
        Assert.Equal("待核对", answer.Points[1].SupportStatus);
        Assert.Equal("provider-format-3.3.3", answer.Points[1].CitationId);
    }

    [Fact]
    public void ValidatorBuildsCalculationNoteAndRemovesRepeatedAdvice()
    {
        var evidence = new EvidenceSnippet(
            "c1",
            "5.3.3",
            "建筑抗震设计规范",
            "content/抗规/5.htm",
            "c5_3_3",
            "长悬臂结构竖向地震作用公式 F_v=α_v G。",
            ContentKind: "Formula");
        var answer = GroundedAnswerValidator.ParseAndValidate("""
            {
              "title":"悬臂梁抗震设计核查",
              "conclusion":"先确定输入，再完成作用、验算和构造核查。",
              "sections":[
                {"title":"地震作用","points":[
                  {"label":"竖向地震","text":"长悬臂构件应核查竖向地震作用。","citationIds":["c1"],"supportStatus":"已核验"},
                  {"label":"重复","text":"长悬臂构件应核查竖向地震作用。","citationIds":["c1"],"supportStatus":"已核验"}
                ]}
              ],
              "formulas":[{"title":"竖向地震作用","latex":"F_v=\\alpha_v G","variables":"F_v、G","conditions":"长悬臂","citationIds":["c1"]}],
              "checklist":[{"item":"竖向地震","requirement":"按适用条件核查","conditions":"长悬臂","status":"已核验","citationIds":["c1"]}],
              "citationIds":["c1"],
              "missingInputs":["设防烈度"],
              "refinementPrompts":["请补充设防烈度。","请补充设防烈度。","请补充悬挑长度。","第四条会被截断。"]
            }
            """, [evidence]);

        Assert.Equal("悬臂梁抗震设计核查", answer.Title);
        Assert.Single(answer.Points!);
        Assert.Single(answer.Sections!);
        Assert.Single(answer.Formulas!);
        Assert.Single(answer.Checklist!);
        Assert.Equal(3, answer.RefinementPrompts!.Count);
    }

    [Fact]
    public async Task RequestIncludesDisciplinePlanAndFormulaFallbackRules()
    {
        var handler = new StubHandler("""
            {"choices":[{"message":{"content":"{\"title\":\"梁设计\",\"conclusion\":\"形成通用设计路线。\",\"sections\":[{\"title\":\"承载能力\",\"points\":[{\"text\":\"按承载能力极限状态核查。\",\"citationIds\":[\"c1\"],\"supportStatus\":\"已核验\"}]}],\"citationIds\":[\"c1\"]}"}}]}
            """);
        using var http = new HttpClient(handler);
        var client = new AiProtocolClient(http);
        var evidence = new EvidenceSnippet("c1", "8.1.1", "混凝土结构设计规范", "p", "a", "梁应进行承载力验算。");
        var plan = EngineeringQuestionPlanner.Build("梁怎么设计");

        await client.AskAsync(
            new("test", AiProtocol.OpenAiChatCompletions, new("https://example.test/v1"), "test-model", "memory-only"),
            "secret",
            new("梁怎么设计", [evidence], AiAnswerMode.Checklist, plan.MissingInputs, plan));

        var instructions = JsonNode.Parse(handler.RequestBody)?["messages"]?[0]?["content"]?.GetValue<string>() ?? string.Empty;
        Assert.Contains("梁类型与适用体系", instructions, StringComparison.Ordinal);
        Assert.Contains("数据不足时", instructions, StringComparison.Ordinal);
        Assert.Contains("不得把通常用于柱墙的轴压比", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void DirectChatPromptUsesReadableMarkdownAndExplainsEngineeringReasoning()
    {
        var request = new GroundedAnswerRequest(
            "梁配筋不满足怎么办？", [], AiAnswerMode.Quick, ["抗震等级"], null, AiAnswerStage.Draft,
            ["混凝土结构设计规范"], "appendix", LightweightDirectChat: true);
        var instructions = AiProtocolClient.RenderInstructionsForDebug(request);
        Assert.DoesNotContain("严格只输出 JSON", instructions, StringComparison.Ordinal);
        Assert.Contains("待核实", instructions, StringComparison.Ordinal);
        Assert.Contains("Markdown", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("为什么/原理", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void DirectChatPromptRequestsInlineAndBlockLatexDelimitersOnly()
    {
        var request = new GroundedAnswerRequest("梁配筋不满足怎么办？", [], LightweightDirectChat: true);
        var instructions = AiProtocolClient.RenderInstructionsForDebug(request);
        Assert.Contains(@"\(", instructions, StringComparison.Ordinal);
        Assert.Contains(@"\[", instructions, StringComparison.Ordinal);
        Assert.Contains("行内公式", instructions, StringComparison.Ordinal);
        Assert.Contains("块公式", instructions, StringComparison.Ordinal);
        Assert.Contains("不要输出裸 $", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void HeavyweightPipelinePromptStillForcesStructuredJsonWhenNotLightweight()
    {
        var request = new GroundedAnswerRequest("梁怎么设计", []);
        var instructions = AiProtocolClient.RenderInstructionsForDebug(request);
        Assert.Contains("严格只输出 JSON", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public void StreamingSupportedOnlyForChatCompletions()
    {
        Assert.True(AiProtocolClient.SupportsStreaming(AiProtocol.OpenAiChatCompletions));
        Assert.False(AiProtocolClient.SupportsStreaming(AiProtocol.OpenAiResponses));
        Assert.False(AiProtocolClient.SupportsStreaming(AiProtocol.AnthropicMessages));
        Assert.False(AiProtocolClient.SupportsStreaming(AiProtocol.GeminiGenerateContent));
    }

    [Fact]
    public async Task LightweightChatCompletionsStreamsDeltasAndReturnsReadableText()
    {
        const string sse = """
            data: {"choices":[{"delta":{"content":"轻量回答"}}]}

            data: {"choices":[{"delta":{"content":"文本。"}}]}

            data: [DONE]

            """;
        var handler = new StreamingStubHandler(sse);
        using var http = new HttpClient(handler);
        var client = new AiProtocolClient(http);
        var received = new StringBuilder();
        var request = new GroundedAnswerRequest("梁配筋不满足", [], LightweightDirectChat: true);

        var answer = await client.AskLightweightAsync(
            new("test", AiProtocol.OpenAiChatCompletions, new("https://example.test/v1/chat/completions"), "test-model", "memory-only"),
            "secret",
            request,
            delta => received.Append(delta));

        Assert.Equal("轻量回答文本。", received.ToString());
        Assert.Equal("轻量回答文本。", answer.Conclusion);
        Assert.Equal("轻量回答文本。", answer.RawModelOutput);
        Assert.Contains("\"stream\":true", handler.RequestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonStreamingProtocolFallsBackToFullResponseForLightweightChat()
    {
        var handler = new StubHandler("""
            {"output_text":"非流式协议完整回答。"}
            """);
        using var http = new HttpClient(handler);
        var client = new AiProtocolClient(http);
        var request = new GroundedAnswerRequest("梁配筋", [], LightweightDirectChat: true);

        var answer = await client.AskLightweightAsync(
            new("test", AiProtocol.OpenAiResponses, new("https://example.test/v1"), "test-model", "memory-only"),
            "secret",
            request,
            null);

        Assert.Equal("非流式协议完整回答。", answer.Conclusion);
        Assert.DoesNotContain("stream", handler.RequestBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LightweightChatCompletionsCanForciblyDegradeToNonStreaming()
    {
        var handler = new StubHandler("""
            {"choices":[{"message":{"content":"降级完整回答。"}}]}
            """);
        using var http = new HttpClient(handler);
        var client = new AiProtocolClient(http);
        var request = new GroundedAnswerRequest("梁配筋", [], LightweightDirectChat: true);

        var answer = await client.AskLightweightAsync(
            new("test", AiProtocol.OpenAiChatCompletions, new("https://example.test/v1/chat/completions"), "test-model", "memory-only"),
            "secret",
            request,
            null,
            forceNonStreaming: true);

        Assert.Equal("降级完整回答。", answer.Conclusion);
        Assert.DoesNotContain("\"stream\":true", handler.RequestBody, StringComparison.Ordinal);
    }

    [Fact]
    public void LightweightDirectChatPromptRequestsBodyFirstWithoutReasoning()
    {
        var request = new GroundedAnswerRequest("梁配筋不满足怎么办？", [], LightweightDirectChat: true);
        var instructions = AiProtocolClient.RenderInstructionsForDebug(request);
        Assert.Contains("不要输出任何思考过程", instructions, StringComparison.Ordinal);
        Assert.Contains("正文优先", instructions, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LightweightChatCompletionsSendsLowReasoningField()
    {
        var handler = new StubHandler("""
            {"choices":[{"message":{"content":"快速回答。"}}]}
            """);
        using var http = new HttpClient(handler);
        var client = new AiProtocolClient(http);
        var request = new GroundedAnswerRequest("梁配筋", [], LightweightDirectChat: true);

        await client.AskLightweightAsync(
            new("test", AiProtocol.OpenAiChatCompletions, new("https://example.test/v1/chat/completions"), "test-model", "memory-only"),
            "secret",
            request,
            null);

        Assert.Contains("\"reasoning_effort\":\"low\"", handler.RequestBody, StringComparison.Ordinal);
        Assert.Contains("\"stream\":true", handler.RequestBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LightweightChatRetriesWithoutLowReasoningFieldWhenGatewayRejectsIt()
    {
        const string sse = """
            data: {"choices":[{"delta":{"content":"回退回答。"}}]}

            data: [DONE]

            """;
        var handler = new RetryStubHandler(400, sse);
        using var http = new HttpClient(handler);
        var client = new AiProtocolClient(http);
        var request = new GroundedAnswerRequest("梁配筋", [], LightweightDirectChat: true);

        var answer = await client.AskLightweightAsync(
            new("test", AiProtocol.OpenAiChatCompletions, new("https://example.test/v1/chat/completions"), "test-model", "memory-only"),
            "secret",
            request,
            null);

        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("\"reasoning_effort\":\"low\"", handler.Requests[0], StringComparison.Ordinal);
        Assert.DoesNotContain("reasoning_effort", handler.Requests[1], StringComparison.Ordinal);
        Assert.Equal("回退回答。", answer.Conclusion);
    }

    [Fact]
    public async Task LightweightChatDoesNotFallBackOnAuthOrRateLimitErrors()
    {
        var handler = new RetryStubHandler(401, "irrelevant");
        using var http = new HttpClient(handler);
        var client = new AiProtocolClient(http);
        var request = new GroundedAnswerRequest("梁配筋", [], LightweightDirectChat: true);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.AskLightweightAsync(
            new("test", AiProtocol.OpenAiChatCompletions, new("https://example.test/v1/chat/completions"), "test-model", "memory-only"),
            "secret",
            request,
            null));

        Assert.Single(handler.Requests);
    }

    private sealed class StubHandler(string response) : HttpMessageHandler
    {
        public string? AuthorizationScheme { get; private set; }
        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            AuthorizationScheme = request.Headers.Authorization?.Scheme;
            RequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class StreamingStubHandler(string sse) : HttpMessageHandler
    {
        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestBody = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    /// <summary>Returns <paramref name="firstStatus"/> on the first call, then a 200
    /// with <paramref name="successBody"/>; records each request body in order.</summary>
    private sealed class RetryStubHandler(int firstStatus, string successBody) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(body);
            if (Requests.Count == 1)
                return new((HttpStatusCode)firstStatus)
                {
                    Content = new StringContent("{\"error\":\"unsupported optional parameter\"}", Encoding.UTF8, "application/json")
                };
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(successBody, Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [Fact]
    public void ParseChatStreamDeltaExtractsReasoningAndContentDeltas()
    {
        var reasoning = AiProtocolClient.ParseChatStreamDelta(
            """{"choices":[{"delta":{"reasoning_content":"思考中"}}]}""");
        Assert.Equal("思考中", reasoning.ReasoningContent);
        Assert.Null(reasoning.Content);

        var content = AiProtocolClient.ParseChatStreamDelta(
            """{"choices":[{"delta":{"content":"正文"}}]}""");
        Assert.Equal("正文", content.Content);
        Assert.Null(content.ReasoningContent);

        var both = AiProtocolClient.ParseChatStreamDelta(
            """{"choices":[{"delta":{"reasoning_content":"思考","content":"回答"}}]}""");
        Assert.Equal("思考", both.ReasoningContent);
        Assert.Equal("回答", both.Content);
    }

    [Fact]
    public void ParseChatStreamDeltaReturnsNullsWhenNoDeltaChannel()
    {
        var parsed = AiProtocolClient.ParseChatStreamDelta("""{"choices":[{"delta":{}}]}""");
        Assert.Null(parsed.Content);
        Assert.Null(parsed.ReasoningContent);
    }

    [Fact]
    public async Task LightweightStreamRaisesRealReasoningDeltasBeforeContent()
    {
        const string sse = """
            data: {"choices":[{"delta":{"reasoning_content":"先思"}}]}

            data: {"choices":[{"delta":{"reasoning_content":"考。"}}]}

            data: {"choices":[{"delta":{"content":"正文"}}]}

            data: {"choices":[{"delta":{"content":"回答。"}}]}

            data: [DONE]

            """;
        var handler = new StreamingStubHandler(sse);
        using var http = new HttpClient(handler);
        var client = new AiProtocolClient(http);
        var reasoning = new StringBuilder();
        var content = new StringBuilder();
        var request = new GroundedAnswerRequest("梁配筋", [], LightweightDirectChat: true);

        var answer = await client.AskLightweightAsync(
            new("test", AiProtocol.OpenAiChatCompletions, new("https://example.test/v1/chat/completions"), "test-model", "memory-only"),
            "secret",
            request,
            delta => content.Append(delta),
            onReasoningContent: delta => reasoning.Append(delta));

        Assert.Equal("先思考。", reasoning.ToString());
        Assert.Equal("正文回答。", content.ToString());
        Assert.Equal("正文回答。", answer.Conclusion);
    }

    [Fact]
    public async Task ReasoningOnlyStreamStillRequiresVisibleContent()
    {
        const string sse = """
            data: {"choices":[{"delta":{"reasoning_content":"只思考"}}]}

            data: [DONE]

            """;
        var handler = new StreamingStubHandler(sse);
        using var http = new HttpClient(handler);
        var client = new AiProtocolClient(http);
        var reasoning = new StringBuilder();
        var request = new GroundedAnswerRequest("梁配筋", [], LightweightDirectChat: true);

        await Assert.ThrowsAsync<InvalidDataException>(() => client.AskLightweightAsync(
            new("test", AiProtocol.OpenAiChatCompletions, new("https://example.test/v1/chat/completions"), "test-model", "memory-only"),
            "secret",
            request,
            null,
            onReasoningContent: delta => reasoning.Append(delta)));

        Assert.Equal("只思考", reasoning.ToString());
    }
}
