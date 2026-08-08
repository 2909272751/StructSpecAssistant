using System.Text.RegularExpressions;

namespace StructSpecAssistant.Core;

internal sealed class NaturalPathComparer : IComparer<string>
{
    public static NaturalPathComparer Instance { get; } = new();

    public int Compare(string? left, string? right)
    {
        if (ReferenceEquals(left, right)) return 0;
        if (left is null) return -1;
        if (right is null) return 1;

        var leftParts = Regex.Split(left.Replace('\\', '/'), @"(\d+)");
        var rightParts = Regex.Split(right.Replace('\\', '/'), @"(\d+)");
        var count = Math.Min(leftParts.Length, rightParts.Length);
        for (var index = 0; index < count; index++)
        {
            if (long.TryParse(leftParts[index], out var leftNumber) &&
                long.TryParse(rightParts[index], out var rightNumber))
            {
                var numeric = leftNumber.CompareTo(rightNumber);
                if (numeric != 0) return numeric;
                continue;
            }

            var text = string.Compare(leftParts[index], rightParts[index], StringComparison.OrdinalIgnoreCase);
            if (text != 0) return text;
        }
        return leftParts.Length.CompareTo(rightParts.Length);
    }
}
