using System;
using System.Linq;

namespace BetterRulesEngine
{
    /// <summary>Available in every expression, as in RulesEngine: <c>ExpressionUtils.CheckContains(x, "a,b")</c>.</summary>
    public static class ExpressionUtils
    {
        public static bool CheckContains(string? check, string? valList) =>
            !string.IsNullOrEmpty(check) && !string.IsNullOrEmpty(valList) &&
            valList!.Split(',').Contains(check, StringComparer.Ordinal);
    }
}
