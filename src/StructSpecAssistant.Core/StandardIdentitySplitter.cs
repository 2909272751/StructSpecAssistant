using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

public sealed record SourcePageIdentity(string SourcePath, string Title, string PlainText);
public sealed record StandardIdentitySegment(string Key, string Name, string? Code, int StartIndex, int EndIndex, bool NeedsReview);

/// <summary>
/// Finds likely individual standards inside a legacy aggregate CHM. It is a pure
/// classifier: callers decide when to persist its result into a staging library.
/// </summary>
public static class StandardIdentitySplitter
{
    private static readonly Regex Code = new(@"\b(?:GB|JGJ|CECS|GB/T)\s*\d{2,6}(?:[-－]\d{4})?\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static IReadOnlyList<StandardIdentitySegment> Split(IReadOnlyList<SourcePageIdentity> pages)
    {
        var starts = new List<(int Index, string Name, string? Code)>();
        for (var index = 0; index < pages.Count; index++)
        {
            var text = $"{pages[index].Title}\n{pages[index].PlainText}";
            var code = Code.Match(text).Value.Trim();
            var isCover = text.Contains("中华人民共和国国家标准", StringComparison.Ordinal) ||
                          text.Contains("行业标准", StringComparison.Ordinal) ||
                          text.Contains("标准", StringComparison.Ordinal) && code.Length > 0;
            if (!isCover || string.IsNullOrWhiteSpace(code)) continue;
            var name = ExtractName(text, code);
            starts.Add((index, name, code));
        }
        if (starts.Count == 0) return [];
        var segments = new List<StandardIdentitySegment>();
        for (var index = 0; index < starts.Count; index++)
        {
            var item = starts[index];
            var end = index + 1 < starts.Count ? starts[index + 1].Index - 1 : pages.Count - 1;
            var key = string.IsNullOrWhiteSpace(item.Code) ? $"segment-{item.Index + 1}" : item.Code.Replace(" ", string.Empty);
            segments.Add(new(key, item.Name, item.Code, item.Index, end, string.IsNullOrWhiteSpace(item.Name)));
        }
        return segments;
    }

    private static string ExtractName(string text, string code)
    {
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()).Where(line => line.Length is >= 4 and <= 80).ToList();
        var codeIndex = lines.FindIndex(line => line.Contains(code, StringComparison.OrdinalIgnoreCase));
        var candidates = lines.Where((line, index) => index != codeIndex &&
            !line.Contains("中华人民共和国", StringComparison.Ordinal) &&
            !line.Contains("标准", StringComparison.OrdinalIgnoreCase) || line.Contains("设计", StringComparison.Ordinal) || line.Contains("规范", StringComparison.Ordinal)).ToList();
        return candidates.FirstOrDefault(line => line.Contains("规范", StringComparison.Ordinal) || line.Contains("标准", StringComparison.Ordinal))
            ?? candidates.FirstOrDefault() ?? string.Empty;
    }
}
