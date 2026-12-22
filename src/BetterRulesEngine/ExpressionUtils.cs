using System;

namespace BetterRulesEngine
{
    /// <summary>Available in every expression, as in RulesEngine: <c>ExpressionUtils.CheckContains(x, "a,b")</c>.</summary>
    public static class ExpressionUtils
    {
        public static bool CheckContains(string? check, string? valList)
        {
            if (string.IsNullOrEmpty(check) || string.IsNullOrEmpty(valList)) return false;
            var list = valList!;
            var target = check!;
            var targetLength = target.Length;
            var start = 0;
            while (start <= list.Length)
            {
                var comma = list.IndexOf(',', start);
                var end = comma < 0 ? list.Length : comma;
                if (end - start == targetLength && string.CompareOrdinal(list, start, target, 0, targetLength) == 0)
                {
                    return true;
                }

                if (comma < 0) break;
                start = comma + 1;
            }

            return false;
        }
    }
}
