using System.Text.Json.Nodes;

namespace StructSpecAssistant.Core;

/// <summary>
/// Validates an optional provider-produced retrieval plan. The provider may suggest
/// queries only; it cannot inject conclusions, citations, or unbounded work.
/// </summary>
public sealed record PlannedQuery(string Id, string Query, string? RequiredKind, int Priority);
public sealed record ParsedQuestionPlan(QuestionRoute Route, IReadOnlyList<PlannedQuery> Tasks, IReadOnlyList<string> MissingConditions);

public static class AiQuestionPlanParser
{
    public static ParsedQuestionPlan Parse(string json, QuestionRoutePlan localRoute)
    {
        var root = JsonNode.Parse(ExtractObject(json))?.AsObject()
            ?? throw new InvalidDataException("检索计划不是 JSON 对象。");
        if (root.ContainsKey("conclusion") || root.ContainsKey("answer") || root.ContainsKey("citationIds"))
            throw new InvalidDataException("检索计划不得包含工程结论或引用。");

        var route = Enum.TryParse<QuestionRoute>(root["route"]?.GetValue<string>(), true, out var parsed)
            ? parsed : localRoute.Route;
        var tasks = new List<PlannedQuery>();
        foreach (var item in root["tasks"]?.AsArray() ?? [])
        {
            var task = item?.AsObject();
            var id = task?["id"]?.GetValue<string>()?.Trim();
            var query = task?["query"]?.GetValue<string>()?.Trim();
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(query)) continue;
            if (query.Length > 160) continue;
            tasks.Add(new(id, query, task?["requiredKind"]?.GetValue<string>()?.Trim(),
                Math.Clamp(task?["priority"]?.GetValue<int>() ?? 99, 1, 99)));
        }
        var conditions = (root["missingConditions"]?.AsArray() ?? [])
            .Select(item => item?.GetValue<string>()?.Trim())
            .Where(item => !string.IsNullOrWhiteSpace(item) && item!.Length <= 80)
            .Cast<string>().Distinct(StringComparer.Ordinal).Take(8).ToList();

        return new(route, tasks.OrderBy(item => item.Priority).Take(localRoute.MaxStructuredTasks).ToList(), conditions);
    }

    private static string ExtractObject(string value)
    {
        var start = value.IndexOf('{'); var end = value.LastIndexOf('}');
        if (start < 0 || end <= start) throw new InvalidDataException("检索计划未返回 JSON。");
        return value[start..(end + 1)];
    }
}
