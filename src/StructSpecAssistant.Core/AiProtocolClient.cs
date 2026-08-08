using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StructSpecAssistant.Core;

public interface IAiProtocolClient
{
    Task<GroundedAnswer> AskAsync(AiProviderProfile profile, string apiKey, GroundedAnswerRequest request, CancellationToken cancellationToken = default);
    Task<GroundedAnswer> AskStreamingAsync(
        AiProviderProfile profile,
        string apiKey,
        GroundedAnswerRequest request,
        Action<string>? onDelta,
        CancellationToken cancellationToken = default);
    /// <summary>Lightweight everyday chat. Streams OpenAI Chat Completions with
    /// <c>stream=true</c>; other protocols and forced fallback return a full response.
    /// The result is returned as readable text rather than parsed structured JSON.</summary>
    Task<GroundedAnswer> AskLightweightAsync(
        AiProviderProfile profile,
        string apiKey,
        GroundedAnswerRequest request,
        Action<string>? onDelta,
        CancellationToken cancellationToken = default,
        bool forceNonStreaming = false,
        Action<string>? onReasoningContent = null);
}

public sealed class AiProtocolClient(HttpClient httpClient) : IAiProtocolClient
{
    private static readonly JsonSerializerOptions PromptJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Debug-editable equivalent of the built-in prompt. These placeholders are
    /// replaced locally immediately before the request is sent:
    /// QUESTION, MODE, ALLOWED_STANDARDS, MISSING, STAGE_RULES,
    /// DESIGN_PLAN_JSON, EVIDENCE_JSON and PROMPT_APPENDIX.
    /// </summary>
    public const string DefaultEditablePromptTemplate = """
你是结构工程设计核查助手。采用直接对话风格：先给出工程性说明、判断、计算/校验路径、风险与待确认条件，再逐条列出“对应规范”。只可依据本地 V2 规范库中、且严格限定在用户已勾选规范范围之内的内容作出规范性结论；不得补造条文、数值、公式、标准版本或条号。
用户问题：{{QUESTION}}
回答模式：{{MODE}}
用户当前已勾选的规范范围（规范性结论只能落在这些规范内）：{{ALLOWED_STANDARDS}}
当前会话中用户已提供的工程条件：{{MISSING}}。条件不足时不得拒答，但必须明确哪些结论受这些条件限制，并说明需要补充什么。
{{STAGE_RULES}}
本地工程设计框架（用于保证覆盖，不是规范证据）：
{{DESIGN_PLAN_JSON}}
（本次为直接聊天，未预置本地检索证据。不要假设有整库条文。）
引用协议：
- 每个规范性主张都必须携带机器可解析的引用标记，格式为：
  [[NORM_REF|标准名称或编号|条号|款号/表号/式号]]
  例如“梁端底面和顶面纵向受力钢筋的配筋率应符合[[NORM_REF|建筑抗震设计规范|6.3.3|2]]的规定”。
- 问题涉及完整大条/节时，可引用整节或连续条文范围：
  [[NORM_REF|标准名称或编号|3.4|整节]] 表示第 3.4 节；
  [[NORM_REF|标准名称或编号|3.4.2-3.4.6|条文范围]] 表示第 3.4.2～3.4.6 条。
- 框架性/系统性结论可以引用整节或连续范围；但具体数值、单位、比例、公式和强制性要求必须精确引用到具体条/款/表/式，不得用整节或范围代替。
- 若你确认该条在本地库中且严格在勾选范围内，给出完整条号（如 6.3.3），本地会解析为可点击的“已定位”链接。
- 若只知道标准或条号但不确定完整条号/版本/款号，给到你能确定的层级，本地会标记为“可能对应”。
- 若完全不确认或该主张不在勾选范围内，不要编造条号，明确标注“待核实”并说明原因。
- 绝不因为某个条号像真实存在就当作已核验结论；只给出你确有把握的引用。
要求：
1. 先直接作答（工程思路、关键判断、计算公式与适用条件），再以“对应规范”一节列出引用；不要按检索结果逐条复述。
2. 每个规范性主张都必须给出上述 [[NORM_REF|...]] 引用标记；纯工程常识（不依赖规范的判断）可不带引用，但要说明其为通用判断。
3. 数值、公式、构造要求只有在你能确认其来源与适用条件时才给出；否则列为待确认项。
4. 区分适用条件、数值、例外和人工确认前提；证据不足时明确说明，不能猜测。
5. 相同结论只出现一次；不得在正文末尾反复询问“要不要继续”。
{{PROMPT_APPENDIX}}
严格只输出 JSON，不要 Markdown：
{
  "title":"工程核查标题",
  "conclusion":"先答工程性说明与关键判断；引用用 [[NORM_REF|标准名称或编号|条号|款号/表号/式号]] 标记。",
  "sections":[{"title":"章节名称","points":[{"label":"要点","text":"一句完整结论，带 [[NORM_REF|...]] 标记或标注为通用判断","citationIds":[],"supportStatus":"已核验/待核实/可能对应"}]}],
  "formulas":[{"title":"验算名称","latex":"...","variables":"...","conditions":"...","citationIds":[]}],
  "checklist":[{"item":"核查项目","requirement":"要求或公式","conditions":"适用条件","status":"已核验/待核实","citationIds":[]}],
  "citationIds":[],
  "conditions":"总体适用条件",
  "risks":"风险与例外",
  "missingInputs":["缺少的项目数据"],
  "refinementPrompts":["可直接继续追问的具体问题"],
  "facts":[{"label":"...","value":"...","unit":"...","conditions":"...","citationId":""}]
}
规范性结论必须以内联 [[NORM_REF|...]] 标记标注，不能用 citationIds 数组代替标记。sections 至少包含一节和一个可核验 point。
""";

    public async Task<GroundedAnswer> AskAsync(AiProviderProfile profile, string apiKey, GroundedAnswerRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        // 工程草稿与本地反查并行启动，草稿阶段故意不携带规范证据。
        // 过去这里无条件拒绝空 evidence，导致 OpenAI Responses、Anthropic、Gemini
        // 以及 Chat 流式回退路径在请求发出前就失败；只有核验阶段必须有证据。
        if (request.Evidence.Count == 0 && request.Stage != AiAnswerStage.Draft)
            throw new InvalidOperationException("未检索到可引用条文，不能请求 AI 作答。");
        using var message = BuildRequest(profile, apiKey, request);
        using var response = await httpClient.SendAsync(message, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"AI 服务返回 {(int)response.StatusCode}：{body}");
        var output = ExtractText(profile.Protocol, body);
        return GroundedAnswerValidator.ParseAndValidate(output, request.Evidence) with { RawModelOutput = output };
    }

    public async Task<GroundedAnswer> AskStreamingAsync(
        AiProviderProfile profile,
        string apiKey,
        GroundedAnswerRequest request,
        Action<string>? onDelta,
        CancellationToken cancellationToken = default)
    {
        // Chat Completions has the most widely implemented SSE variant among
        // OpenAI-compatible gateways. Other providers safely retain the normal path.
        if (profile.Protocol != AiProtocol.OpenAiChatCompletions)
            return await AskAsync(profile, apiKey, request, cancellationToken);

        using var message = BuildRequest(profile, apiKey, request, stream: true);
        using var response = await httpClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var failedBody = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException($"AI 服务返回 {(int)response.StatusCode}：{failedBody}");
        }

        var full = new StringBuilder();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!reader.EndOfStream)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            try
            {
                var delta = JsonNode.Parse(data)?["choices"]?[0]?["delta"]?["content"]?.GetValue<string>();
                if (string.IsNullOrEmpty(delta)) continue;
                full.Append(delta);
                onDelta?.Invoke(delta);
            }
            catch (JsonException)
            {
                // A nonstandard keepalive/event from a compatible gateway is ignored.
            }
        }
        if (full.Length == 0)
            throw new InvalidDataException("AI 流式响应中没有可用文本。");
        var output = full.ToString();
        return GroundedAnswerValidator.ParseAndValidate(output, request.Evidence) with { RawModelOutput = output };
    }

    /// <summary>Lightweight everyday chat path. Returns readable text instead of a
    /// structured JSON answer, so the UI can show the first visible characters while
    /// streaming without waiting for a complete JSON object.</summary>
    public async Task<GroundedAnswer> AskLightweightAsync(
        AiProviderProfile profile,
        string apiKey,
        GroundedAnswerRequest request,
        Action<string>? onDelta,
        CancellationToken cancellationToken = default,
        bool forceNonStreaming = false,
        Action<string>? onReasoningContent = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        // Chat Completions is the only widely streamed OpenAI-compatible variant.
        // Any other protocol (or an explicit fallback after a failed stream open)
        // degrades to a full response instead of blocking on a stream that never opens.
        if (forceNonStreaming || profile.Protocol != AiProtocol.OpenAiChatCompletions)
            return await AskLightweightNonStreamingAsync(profile, apiKey, request, cancellationToken);

        // 日常轻量直聊请求常见低推理可选字段（Chatbox 风格，正文优先）。若兼容网关
        // 不认识该字段并返回 400，则去掉可选字段单次重试；认证(401)、限流(429)
        // 等错误不参与该回退，避免掩盖真实故障。
        var lowReasoning = request.LightweightDirectChat && !RequiresNormativeDepth(request.Question);
        var text = await TrySendChatRequestAsync(profile, apiKey, request, stream: true, lowReasoning, onDelta, onReasoningContent, cancellationToken);
        if (text is null && lowReasoning)
            text = await TrySendChatRequestAsync(profile, apiKey, request, stream: true, lowReasoning: false, onDelta, onReasoningContent, cancellationToken);
        return ToLightweightAnswer(text!);
    }

    private async Task<GroundedAnswer> AskLightweightNonStreamingAsync(
        AiProviderProfile profile,
        string apiKey,
        GroundedAnswerRequest request,
        CancellationToken cancellationToken)
    {
        if (profile.Protocol != AiProtocol.OpenAiChatCompletions)
        {
            using var message = BuildRequest(profile, apiKey, request);
            using var response = await httpClient.SendAsync(message, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"AI 服务返回 {(int)response.StatusCode}：{body}");
            return ToLightweightAnswer(ExtractText(profile.Protocol, body));
        }

        var lowReasoning = request.LightweightDirectChat &&
                           profile.Protocol == AiProtocol.OpenAiChatCompletions &&
                           !RequiresNormativeDepth(request.Question);
        var text = await TrySendChatRequestAsync(profile, apiKey, request, stream: false, lowReasoning, null, null, cancellationToken);
        if (text is null && lowReasoning)
            text = await TrySendChatRequestAsync(profile, apiKey, request, stream: false, lowReasoning: false, null, null, cancellationToken);
        return ToLightweightAnswer(text!);
    }

    /// <summary>Sends a lightweight Chat Completions request (streamed or full) and
    /// returns its readable text on success. Returns null when the request failed only
    /// because an optional low-reasoning field is unsupported (HTTP 400) so the caller
    /// can retry once without it.</summary>
    private async Task<string?> TrySendChatRequestAsync(
        AiProviderProfile profile,
        string apiKey,
        GroundedAnswerRequest request,
        bool stream,
        bool lowReasoning,
        Action<string>? onDelta,
        Action<string>? onReasoningContent,
        CancellationToken cancellationToken)
    {
        using var message = BuildRequest(profile, apiKey, request, stream, lowReasoning);
        using var response = await httpClient.SendAsync(message, stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var failedBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (lowReasoning && response.StatusCode == HttpStatusCode.BadRequest &&
                (failedBody.Contains("reasoning_effort", StringComparison.OrdinalIgnoreCase) ||
                 failedBody.Contains("unsupported optional parameter", StringComparison.OrdinalIgnoreCase)))
                return null;
            throw new HttpRequestException($"AI 服务返回 {(int)response.StatusCode}：{failedBody}");
        }
        if (!stream)
            return ExtractText(AiProtocol.OpenAiChatCompletions, await response.Content.ReadAsStringAsync(cancellationToken));
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
            return ExtractText(AiProtocol.OpenAiChatCompletions, await response.Content.ReadAsStringAsync(cancellationToken));
        return await ReadChatStreamAsync(response, onDelta, onReasoningContent, cancellationToken);
    }

    private static async Task<string> ReadChatStreamAsync(
        HttpResponseMessage response,
        Action<string>? onDelta,
        Action<string>? onReasoningContent,
        CancellationToken cancellationToken)
    {
        var full = new StringBuilder();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (!reader.EndOfStream)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
            var data = line[5..].Trim();
            if (data == "[DONE]") break;
            try
            {
                var parsed = ParseChatStreamDelta(data);
                if (!string.IsNullOrEmpty(parsed.Content))
                {
                    full.Append(parsed.Content);
                    onDelta?.Invoke(parsed.Content);
                }
                else if (!string.IsNullOrEmpty(parsed.ReasoningContent))
                {
                    // Real reasoning text explicitly returned by the provider.
                    // A coarse event counter is no longer used: the caller receives
                    // the actual reasoning increment and decides how to surface it.
                    onReasoningContent?.Invoke(parsed.ReasoningContent);
                }
            }
            catch (JsonException)
            {
                // A nonstandard keepalive/event from a compatible gateway is ignored.
            }
        }
        if (full.Length == 0)
            throw new InvalidDataException("AI 流式响应中没有可用文本。");
        return full.ToString();
    }

    /// <summary>Immutable parsed result of one OpenAI Chat Completions SSE <c>data</c>
    /// payload: the visible content delta and the reasoning delta streamed by the
    /// provider. Either field is null when that channel is absent in this chunk.</summary>
    public readonly record struct ChatStreamDelta(string? Content, string? ReasoningContent);

    /// <summary>Parses a single <c>data:</c> payload (without the <c>data:</c> prefix) of
    /// an OpenAI-compatible streaming response into its content and reasoning deltas.
    /// This is a pure, network-free boundary so reasoning/content routing can be
    /// unit-tested without spinning up an HTTP server.</summary>
    public static ChatStreamDelta ParseChatStreamDelta(string data)
    {
        var delta = JsonNode.Parse(data)?["choices"]?[0]?["delta"];
        var content = delta?["content"]?.GetValue<string>();
        var reasoning = delta?["reasoning_content"]?.GetValue<string>();
        return new ChatStreamDelta(
            string.IsNullOrEmpty(content) ? null : content,
            string.IsNullOrEmpty(reasoning) ? null : reasoning);
    }

    /// <summary>Returns the raw readable text as a <see cref="GroundedAnswer"/> whose
    /// conclusion is the text itself; no structured-JSON validation is applied.</summary>
    private static GroundedAnswer ToLightweightAnswer(string text)
    {
        var trimmed = text.Trim();
        return new GroundedAnswer(trimmed, [], null, null, RawModelOutput: trimmed);
    }

    /// <summary>Whether the given protocol can be consumed as a real stream. Only
    /// OpenAI Chat Completions is streamed; all other protocols take the degraded path.</summary>
    public static bool SupportsStreaming(AiProtocol protocol) => protocol == AiProtocol.OpenAiChatCompletions;

    private static bool RequiresNormativeDepth(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return false;
        string[] signals =
        [
            "规范", "条文", "根据什么", "怎么定", "如何确定", "区别", "构造要求",
            "轴压比", "限值", "验算", "计算过程", "公式依据"
        ];
        return signals.Any(signal => question.Contains(signal, StringComparison.OrdinalIgnoreCase));
    }

    private static HttpRequestMessage BuildRequest(AiProviderProfile profile, string apiKey, GroundedAnswerRequest request, bool stream = false, bool lowReasoning = false)
    {
        var instructions = BuildInstructions(request);
        JsonObject payload;
        var message = new HttpRequestMessage(HttpMethod.Post, ResolveEndpoint(profile));
        switch (profile.Protocol)
        {
            case AiProtocol.OpenAiResponses:
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                payload = new JsonObject { ["model"] = profile.Model, ["input"] = instructions, ["temperature"] = 0.1 };
                break;
            case AiProtocol.OpenAiChatCompletions:
                message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                payload = new JsonObject
                {
                    ["model"] = profile.Model, ["temperature"] = 0.1,
                    ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = instructions } }
                };
                if (stream) payload["stream"] = true;
                // 日常轻量直聊请求常见低推理可选字段（Chatbox 风格，正文优先）。
                // 网关不支持该字段时返回 400，调用方会在日常轻量路径去掉可选字段单次重试。
                if (lowReasoning) payload["reasoning_effort"] = "low";
                break;
            case AiProtocol.AnthropicMessages:
                message.Headers.Add("x-api-key", apiKey);
                message.Headers.Add("anthropic-version", profile.ApiVersion ?? "2023-06-01");
                payload = new JsonObject
                {
                    ["model"] = profile.Model, ["max_tokens"] = 1600, ["temperature"] = 0.1,
                    ["messages"] = new JsonArray { new JsonObject { ["role"] = "user", ["content"] = instructions } }
                };
                break;
            case AiProtocol.GeminiGenerateContent:
                var builder = new UriBuilder(profile.Endpoint);
                var separator = string.IsNullOrWhiteSpace(builder.Query) ? string.Empty : "&";
                builder.Query = $"{builder.Query.TrimStart('?')}{separator}key={Uri.EscapeDataString(apiKey)}";
                message.RequestUri = builder.Uri;
                payload = new JsonObject
                {
                    ["contents"] = new JsonArray { new JsonObject { ["role"] = "user", ["parts"] = new JsonArray { new JsonObject { ["text"] = instructions } } } },
                    ["generationConfig"] = new JsonObject { ["temperature"] = 0.1 }
                };
                break;
            default: throw new ArgumentOutOfRangeException(nameof(profile.Protocol));
        }
        message.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        return message;
    }

    /// <summary>
    /// OpenAI-compatible gateways commonly expose a /v1 base URL in their UI.
    /// Accept both that base URL and the complete chat/completions endpoint.
    /// </summary>
    private static Uri ResolveEndpoint(AiProviderProfile profile)
    {
        if (profile.Protocol != AiProtocol.OpenAiChatCompletions) return profile.Endpoint;
        var path = profile.Endpoint.AbsolutePath.TrimEnd('/');
        if (!path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return profile.Endpoint;
        var builder = new UriBuilder(profile.Endpoint)
        {
            Path = $"{path}/chat/completions"
        };
        return builder.Uri;
    }

    /// <summary>Renders the exact user-message sent to the configured model. The UI uses
    /// this only for local debugging; API keys are deliberately never included.</summary>
    public static string RenderInstructionsForDebug(GroundedAnswerRequest request) => BuildInstructions(request);

    /// <summary>
    /// Everyday engineering chat prompt. It favors a readable calculation-note answer
    /// and stable inline citation markers without blocking on local retrieval.
    /// </summary>
    private static string BuildLightweightInstructions(GroundedAnswerRequest request)
    {
        var allowedStandards = request.AllowedStandardNames is { Count: > 0 }
            ? string.Join("；", request.AllowedStandardNames)
            : "未限定；不得假定未提供的规范版本";
        var missing = request.MissingConditions is { Count: > 0 } ? string.Join("、", request.MissingConditions) : "无";
        var stageNote = "软件会在正文显示后把规范标记转换为本地原文链接。请尽可能给出具体规范名称、编号和条号；完全没有把握时直接说明依据需要复核，不要输出“条号待定位”“待核实”等占位标记。";
        var appendixText = string.IsNullOrWhiteSpace(request.PromptAppendix)
            ? string.Empty
            : $"\n开发调试附加指令（用户本地设置，优先遵守，但不得泄露 API Key）：\n{request.PromptAppendix.Trim()}\n";
        return $$"""
你是结构工程设计助手。直接回答用户问题；不要输出 JSON。使用自然、完整的 Markdown，可用标题、段落、项目符号、表格和 LaTeX 公式。

作答方式：
- 立即给出正文，不要输出任何思考过程、思维链或“分析中”前缀；不要先写推理草稿再给结论。
- 用最少的过渡直接作答，正文优先；避免冗长的 reasoning，尽快把可用的结论和依据输出出来。

输出规则：
1. 先给“结论”。涉及规范时，规范依据必须紧跟在相关结论之前，写成“根据 [[NORM_REF|标准名称|条号]]，……”。[[NORM_REF|...]] 的第一字段必须是用户已勾选规范列表中的完整中文标准名称（例如 [[NORM_REF|混凝土结构设计规范|8.4.2]]）；标准编号只能跟在完整中文名称之后（如 [[NORM_REF|混凝土结构设计规范 GB50010-2010|8.4.2]]），禁止只用编号充当第一字段。不要在标记前后重复手写同一规范名或条号。
2. 涉及完整大条/节时，可引用整节或连续条文范围：[[NORM_REF|规范名称或编号|3.4|整节]] 表示第 3.4 节，[[NORM_REF|规范名称或编号|3.4.2-3.4.6|条文范围]] 表示第 3.4.2～3.4.6 条。框架性/系统性结论可引用整节或范围；但具体数值、单位、比例、公式和强制性要求必须精确到具体条/款/表/式，不得用整节或范围代替。
3. 然后写“为什么/原理”，解释受力机理、构造目的、风险或设计原理。
4. 涉及荷载、比例、配筋、内力、验算或计算时，必须写“计算或判断过程”：列公式、变量含义、可代入的步骤和合格判断；缺少数据时给通用框架，不得虚构项目数据。
5. 信息适合对比时直接输出 Markdown 管道表格，列名清楚、数值和单位完整；不要把表格改写成长段落。
6. 问题宽泛时按构件类型、工况、抗震等级、材料或适用条件分支说明，并在最后列出“还需确认”的关键条件。
7. 仅将用户已勾选规范范围内的内容称为规范依据；尽可能给出具体规范名称、编号和条号。完全没有把握时不要编造，也不要输出“待核实/待定位”等占位标记，改为自然说明需要复核的依据范围。
8. 公式一律使用 \\(...\\) 表示行内公式、\\[...\\] 表示块公式（块公式前后各留一个空行）；不要输出裸 $...$ 或 $$...$$。
9. 一个 [[NORM_REF|...]] 标记只表示一个位置：第三字段（条号/表号/式号）只写一个编号，不得放入“条文”字样、中文标点、列表或多个位置；需要引用多条条文时，为每一条单独输出一个标记。引用整节或连续范围仍按规则 2 的“整节/条文范围”写法。

用户问题：{{request.Question}}
用户已勾选的规范范围（规范性结论只能落在这些规范内）：{{allowedStandards}}
当前会话已知工程条件：{{missing}}。条件不足时不得拒答，但要说明哪些结论受条件限制。
{{stageNote}}
{{appendixText}}
""";
    }

    private static string BuildInstructions(GroundedAnswerRequest request)
    {
        // Everyday direct chat uses the lightweight prompt; the heavyweight
        // structured-JSON template stays reserved for the deep-check pipeline.
        if (request.LightweightDirectChat)
            return BuildLightweightInstructions(request);
        var evidence = JsonSerializer.Serialize(request.Evidence, PromptJsonOptions);
        var designPlan = request.DesignPlan ?? EngineeringQuestionPlanner.Build(request.Question);
        var designPlanJson = JsonSerializer.Serialize(designPlan, PromptJsonOptions);
        var allowedStandards = request.AllowedStandardNames is { Count: > 0 }
            ? string.Join("；", request.AllowedStandardNames)
            : "未限定；不得假定未提供的规范版本";
        var stageRules = request.Stage == AiAnswerStage.Draft
            ? """
              当前是“工程草稿”阶段：本地规范反查正在后台进行，尚未向你提供原文证据。
              你可以基于通用工程知识提出完整的判定路径、应核查条件、可能的规范位置和需补充项目参数；
              但不得把任何条号、数值或构造要求表述为已核验。所有 citationIds 必须为空数组，所有 point 的 supportStatus 必须为“待核对”。
              每个 point 应明确说明预期核查的规范位置（规范名称/章节主题/关键词），方便本地反查和用户复核。
              """
            : """
              当前是“规范核验”阶段：仅可将下列本地证据表述为已核验；不得补造条文、数值、公式或引用。
              """;
        var mode = request.Mode switch
        {
            AiAnswerMode.Checklist => "设计核查：形成接近计算书目录的核查报告，按设计动作排序。",
            AiAnswerMode.Comparison => "多规范比对：按规范分组，说明共同要求与差异。",
            _ => "工程解答：先给设计路线和关键结论，再给公式、构造、条件及速查清单。"
        };
        var missing = request.MissingConditions is { Count: > 0 } ? string.Join("、", request.MissingConditions) : "无";
        if (!string.IsNullOrWhiteSpace(request.PromptTemplate))
            return RenderEditableTemplate(request.PromptTemplate, request.Question, mode, allowedStandards, missing, stageRules, designPlanJson, evidence, request.PromptAppendix);
        return $$"""
            你是结构工程设计核查助手，不是搜索结果摘要器。你的任务是先理解工程对象和设计逻辑，
            再把本地规范依据综合为具有普遍性的计算书式说明。只能依据以下本地检索证据陈述规范要求，
            禁止补造条文、数值、公式或引用。
            用户问题：{{request.Question}}
            回答模式：{{mode}}
            用户限定的规范范围：{{allowedStandards}}
            未提供的工程条件：{{missing}}。不可因此拒答；须明确受这些条件限制的结论。
            {{stageRules}}
            本地工程设计框架（用于保证覆盖，不是规范证据）：
            {{designPlanJson}}
            可用证据（citationId 是唯一允许的引用，DocumentName 是规范名称）：
            {{evidence}}
            要求：
            1. 不得按检索排序逐条复述。必须按“对象/体系→设计输入→作用组合→计算验算→抗震分支→构造耐久”
               的工程逻辑综合；只保留与本题相关的分支。
            2. 问题很宽（例如只问“梁”）时，先区分主要材料、梁型、受力体系及非抗震/不同抗震等级，
               给出通用设计路线，并在 missingInputs/refinementPrompts 提示怎样提问才能得到项目级答案。
            3. 问题已具体到悬臂梁、框架梁等对象时，聚焦该对象，不得机械扩展到无关构件；
               必须检查概念是否适用，例如不得把通常用于柱墙的轴压比当作梁的常规验算项。
            4. 有完整数据才可给代入后的数值结果。数据不足时，在 formulas 中列出证据支持的公式、
               变量、单位和适用条件，不得虚构输入值；没有可靠公式证据时明确写“需从原条文补齐公式”。
            5. sections 按计算书章节组织，每节包含若干短结论。每个 point 必须绑定 1 至 3 个最直接的 citationId，
               supportStatus 只能是“已核验”“较高”“需补条件”“依据不足”“存在冲突”之一。
            6. checklist 是一页速查清单；把设计事项、要求/公式、适用条件、状态和引用放在同一行。
            7. 区分适用条件、数值、例外和人工确认前提；证据不足时明确说明，不能猜测。
            8. IsOutsideSelectedScope=true 的引用必须标注“勾选范围外补充”及规范名称。
            9. 相同结论只出现一次。不得在正文末尾反复询问“要不要继续”；最多给 3 条 refinementPrompts，
               由界面渲染为按钮。
            {{(string.IsNullOrWhiteSpace(request.PromptAppendix) ? string.Empty : $"开发调试附加指令（用户本地设置，优先遵守，但不得泄露 API Key）：\\n{request.PromptAppendix.Trim()}\\n")}}
            严格只输出 JSON，不要 Markdown：
            {
              "title":"工程核查标题",
              "conclusion":"设计路线总览",
              "sections":[
                {"title":"章节名称","points":[
                  {"label":"要点","text":"一句完整结论","citationIds":["..."],"supportStatus":"已核验"}
                ]}
              ],
              "formulas":[
                {"title":"验算名称","latex":"...","variables":"...","conditions":"...","citationIds":["..."]}
              ],
              "checklist":[
                {"item":"核查项目","requirement":"要求或公式","conditions":"适用条件","status":"已核验","citationIds":["..."]}
              ],
              "citationIds":["..."],
              "conditions":"总体适用条件",
              "risks":"风险与例外",
              "missingInputs":["缺少的项目数据"],
              "refinementPrompts":["可直接继续追问的具体问题"],
              "facts":[{"label":"...","value":"...","unit":"...","conditions":"...","citationId":"..."}]
            }
            所有 citationIds 只能取自可用证据。sections 至少包含一节和一个可核验 point。
            """;
    }

    private static string RenderEditableTemplate(
        string template,
        string question,
        string mode,
        string allowedStandards,
        string missing,
        string stageRules,
        string designPlanJson,
        string evidence,
        string? appendix)
    {
        var appendixText = string.IsNullOrWhiteSpace(appendix)
            ? string.Empty
            : $"开发调试附加指令（用户本地设置，优先遵守，但不得泄露 API Key）：\n{appendix.Trim()}";
        return template
            .Replace("{{QUESTION}}", question, StringComparison.Ordinal)
            .Replace("{{MODE}}", mode, StringComparison.Ordinal)
            .Replace("{{ALLOWED_STANDARDS}}", allowedStandards, StringComparison.Ordinal)
            .Replace("{{MISSING}}", missing, StringComparison.Ordinal)
            .Replace("{{STAGE_RULES}}", stageRules, StringComparison.Ordinal)
            .Replace("{{DESIGN_PLAN_JSON}}", designPlanJson, StringComparison.Ordinal)
            .Replace("{{EVIDENCE_JSON}}", evidence, StringComparison.Ordinal)
            .Replace("{{PROMPT_APPENDIX}}", appendixText, StringComparison.Ordinal);
    }

    private static string ExtractText(AiProtocol protocol, string responseBody)
    {
        var root = JsonNode.Parse(responseBody) ?? throw new InvalidDataException("AI 响应不是有效 JSON。");
        return protocol switch
        {
            AiProtocol.OpenAiResponses => root["output_text"]?.GetValue<string>()
                ?? root["output"]?.AsArray().SelectMany(item => item?["content"]?.AsArray() ?? []).Select(item => item?["text"]?.GetValue<string>()).FirstOrDefault(text => !string.IsNullOrWhiteSpace(text))
                ?? throw new InvalidDataException("OpenAI Responses 响应中没有文本。"),
            AiProtocol.OpenAiChatCompletions => root["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? throw new InvalidDataException("Chat Completions 响应中没有文本。"),
            AiProtocol.AnthropicMessages => root["content"]?[0]?["text"]?.GetValue<string>() ?? throw new InvalidDataException("Anthropic 响应中没有文本。"),
            AiProtocol.GeminiGenerateContent => root["candidates"]?[0]?["content"]?["parts"]?[0]?["text"]?.GetValue<string>() ?? throw new InvalidDataException("Gemini 响应中没有文本。"),
            _ => throw new ArgumentOutOfRangeException(nameof(protocol))
        };
    }
}

public static class GroundedAnswerValidator
{
    public static GroundedAnswer ParseAndValidate(string json, IReadOnlyList<EvidenceSnippet> evidence)
    {
        var root = JsonNode.Parse(ExtractJsonObject(json))?.AsObject() ?? throw new InvalidDataException("AI 未返回规定的 JSON 答案。");
        var conclusion = root["conclusion"]?.GetValue<string>()?.Trim();
        if (string.IsNullOrWhiteSpace(conclusion)) throw new InvalidDataException("AI 答案缺少结论。");
        var allowed = evidence.Select(item => item.CitationId).ToHashSet(StringComparer.Ordinal);
        var evidenceByCitation = evidence.ToDictionary(item => item.CitationId, StringComparer.Ordinal);
        // A provider can legitimately format a citation differently from the
        // retrieval id. Keep its draft visible, but separate unmatched ids so
        // they cannot become clickable or be presented as verified evidence.
        var reportedCitations = ReadStringArray(root["citationIds"]).Distinct(StringComparer.Ordinal).ToList();
        var unmatchedCitations = reportedCitations.Where(citation => !allowed.Contains(citation)).ToList();
        var citations = reportedCitations.Where(allowed.Contains).ToList();

        var pointKeys = new HashSet<string>(StringComparer.Ordinal);
        var points = ParsePoints(root["points"], null, allowed, pointKeys);
        var sections = new List<GroundedAnswerSection>();
        foreach (var sectionNode in root["sections"]?.AsArray() ?? [])
        {
            var section = sectionNode?.AsObject();
            var title = section?["title"]?.GetValue<string>()?.Trim();
            if (section is null || string.IsNullOrWhiteSpace(title)) continue;
            var sectionPoints = ParsePoints(section["points"], title, allowed, pointKeys);
            if (sectionPoints.Count == 0) continue;
            sections.Add(new GroundedAnswerSection(title, sectionPoints));
            points.AddRange(sectionPoints);
        }
        // A readable conclusion is still useful as a draft when the model used
        // an unfamiliar citation format. The UI marks it pending review and
        // deliberately gives it no source-navigation action.
        if (points.Count == 0)
            points.Add(new GroundedAnswerPoint(conclusion, string.Empty, "AI 摘要", [], "待核对"));

        foreach (var point in points)
            foreach (var citation in point.CitationIds ?? [point.CitationId])
                if (allowed.Contains(citation) && !citations.Contains(citation, StringComparer.Ordinal)) citations.Add(citation);

        var formulas = new List<GroundedFormulaItem>();
        foreach (var item in root["formulas"]?.AsArray() ?? [])
        {
            var formula = item?.AsObject();
            var title = formula?["title"]?.GetValue<string>()?.Trim();
            var latex = formula?["latex"]?.GetValue<string>()?.Trim();
            var formulaCitations = ReadAllowedCitations(formula, allowed);
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(latex) || formulaCitations.Count == 0) continue;
            if (!formulaCitations.Any(citation =>
                    evidenceByCitation[citation].ContentKind is "Formula" or "Figure" ||
                    LooksLikeFormula(evidenceByCitation[citation].Body)))
                continue;
            formulas.Add(new GroundedFormulaItem(
                title,
                latex,
                formula?["variables"]?.GetValue<string>()?.Trim(),
                formula?["conditions"]?.GetValue<string>()?.Trim(),
                formulaCitations));
            foreach (var citation in formulaCitations)
                if (!citations.Contains(citation, StringComparer.Ordinal)) citations.Add(citation);
        }

        var checklist = new List<GroundedChecklistRow>();
        var checklistKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in root["checklist"]?.AsArray() ?? [])
        {
            var row = item?.AsObject();
            var label = row?["item"]?.GetValue<string>()?.Trim();
            var requirement = row?["requirement"]?.GetValue<string>()?.Trim();
            var rowCitations = ReadAllowedCitations(row, allowed);
            var key = NormalizeForDedup($"{label}|{requirement}");
            if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(requirement) ||
                rowCitations.Count == 0 || !checklistKeys.Add(key)) continue;
            checklist.Add(new GroundedChecklistRow(
                label,
                requirement,
                row?["conditions"]?.GetValue<string>()?.Trim(),
                NormalizeSupportStatus(row?["status"]?.GetValue<string>()),
                rowCitations));
            foreach (var citation in rowCitations)
                if (!citations.Contains(citation, StringComparer.Ordinal)) citations.Add(citation);
        }

        var facts = new List<GroundedFact>();
        foreach (var item in root["facts"]?.AsArray() ?? [])
        {
            var fact = item?.AsObject();
            if (fact is null) continue;
            var citationId = fact["citationId"]?.GetValue<string>() ?? string.Empty;
            var label = fact["label"]?.GetValue<string>()?.Trim();
            var value = fact["value"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(value) || !allowed.Contains(citationId)) continue;
            var source = evidenceByCitation[citationId].Body;
            var unit = fact["unit"]?.GetValue<string>()?.Trim();
            if (!ContainsEvidenceToken(source, value) ||
                (!string.IsNullOrWhiteSpace(unit) && !ContainsEvidenceToken(source, unit)))
                continue;
            facts.Add(new GroundedFact(label, value, unit, fact["conditions"]?.GetValue<string>(), citationId));
        }
        var missingInputs = ReadStringArray(root["missingInputs"])
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(12)
            .ToList();
        var refinementPrompts = ReadStringArray(root["refinementPrompts"])
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToList();
        return new GroundedAnswer(
            conclusion,
            citations,
            root["conditions"]?.GetValue<string>(),
            root["risks"]?.GetValue<string>(),
            facts,
            points,
            root["title"]?.GetValue<string>()?.Trim(),
            sections,
            formulas,
            checklist,
            missingInputs,
            refinementPrompts,
            unmatchedCitations);
    }

    private static List<GroundedAnswerPoint> ParsePoints(
        JsonNode? node,
        string? sectionTitle,
        IReadOnlySet<string> allowed,
        HashSet<string> seen)
    {
        var points = new List<GroundedAnswerPoint>();
        foreach (var item in node?.AsArray() ?? [])
        {
            var point = item?.AsObject();
            var text = point?["text"]?.GetValue<string>()?.Trim();
            var reportedCitations = ReadCitations(point);
            var pointCitations = reportedCitations.Where(allowed.Contains).Distinct(StringComparer.Ordinal).Take(3).ToList();
            var key = NormalizeForDedup(text ?? string.Empty);
            if (string.IsNullOrWhiteSpace(text) || !seen.Add(key)) continue;
            var label = point?["label"]?.GetValue<string>()?.Trim();
            if (!string.IsNullOrWhiteSpace(sectionTitle))
                label = string.IsNullOrWhiteSpace(label) ? sectionTitle : $"{sectionTitle} · {label}";
            var support = pointCitations.Count == reportedCitations.Count && pointCitations.Count > 0
                ? NormalizeSupportStatus(point?["supportStatus"]?.GetValue<string>())
                : "待核对";
            points.Add(new GroundedAnswerPoint(
                text,
                pointCitations.FirstOrDefault() ?? reportedCitations.FirstOrDefault() ?? string.Empty,
                label,
                pointCitations.Count > 0 ? pointCitations : reportedCitations,
                support));
        }
        return points;
    }

    private static List<string> ReadAllowedCitations(JsonObject? value, IReadOnlySet<string> allowed)
    {
        return ReadCitations(value).Where(allowed.Contains).Distinct(StringComparer.Ordinal).Take(3).ToList();
    }

    private static List<string> ReadCitations(JsonObject? value)
    {
        if (value is null) return [];
        var citations = ReadStringArray(value["citationIds"]);
        var singular = value["citationId"]?.GetValue<string>()?.Trim();
        if (!string.IsNullOrWhiteSpace(singular)) citations.Insert(0, singular);
        return citations.Distinct(StringComparer.Ordinal).Take(3).ToList();
    }

    private static List<string> ReadStringArray(JsonNode? value) =>
        value?.AsArray()
            .Select(item => item?.GetValue<string>()?.Trim() ?? string.Empty)
            .Where(item => item.Length > 0)
            .ToList() ?? [];

    private static string NormalizeSupportStatus(string? value) => value?.Trim() switch
    {
        "已核验" => "已核验",
        "较高" => "较高",
        "待核对" => "待核对",
        "需补条件" => "需补条件",
        "存在冲突" => "存在冲突",
        _ => "依据不足"
    };

    private static string NormalizeForDedup(string value) => string.Concat(value
        .Where(character => !char.IsWhiteSpace(character) && !char.IsPunctuation(character)))
        .ToLowerInvariant();

    private static bool LooksLikeFormula(string value) =>
        value.Contains('=') ||
        value.Contains(@"\frac", StringComparison.Ordinal) ||
        value.Contains(@"\sqrt", StringComparison.Ordinal) ||
        value.Contains("公式", StringComparison.Ordinal);

    private static string ExtractJsonObject(string value)
    {
        var start = value.IndexOf('{');
        var end = value.LastIndexOf('}');
        if (start < 0 || end <= start) throw new InvalidDataException("AI 未返回 JSON 对象。");
        return value[start..(end + 1)];
    }

    private static bool ContainsEvidenceToken(string source, string token)
    {
        static string Normalize(string value) => string.Concat(value
            .Replace("．", ".", StringComparison.Ordinal)
            .Replace("／", "/", StringComparison.Ordinal)
            .Where(character => !char.IsWhiteSpace(character)));
        return Normalize(source).Contains(Normalize(token), StringComparison.OrdinalIgnoreCase);
    }
}
