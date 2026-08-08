namespace StructSpecAssistant.Core;

/// <summary>
/// A local-only routing decision. It bounds work before a provider is contacted,
/// so an unavailable provider can never make local retrieval slow or unavailable.
/// </summary>
public static class QuestionModeRouter
{
    public static QuestionRoutePlan Plan(QueryUnderstanding understanding)
    {
        if (understanding.Intent is QueryIntent.ExactClause)
            return new(QuestionRoute.Fast, 36, 0, 6, false, false);

        if (!understanding.IsBroad && understanding.Intent is QueryIntent.NumericValue or QueryIntent.Formula)
            return new(QuestionRoute.Fast, 56, 1, 8, false, true);

        if (understanding.IsBroad || understanding.Intent is QueryIntent.Checklist or QueryIntent.Comparison or QueryIntent.ConstructionSummary)
            return new(QuestionRoute.Deep, 140, 8, 28, true, true);

        return new(QuestionRoute.Standard, 90, 4, 16, true, true);
    }
}
