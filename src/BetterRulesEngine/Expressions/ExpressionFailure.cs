using System.Collections.Generic;

namespace BetterRulesEngine
{
    /// <summary>
    /// Which part of an expression failed while it was evaluated, and why. Found by evaluating the expression once more
    /// after it has failed; see <see cref="RuleEngineOptions.ExplainErrors"/>.
    /// </summary>
    public sealed class ExpressionFailure
    {
        internal ExpressionFailure(string message, string part, IReadOnlyDictionary<string, object?> values)
        {
            Message = message;
            Part = part;
            Values = values;
        }

        /// <summary>
        /// The reason, such as <c>`l.Sku` is null for l = order.Lines[1], so `.StartsWith("B")` cannot be called.</c>
        /// Apart from the text of the original exception, it holds no values.
        /// </summary>
        public string Message { get; }

        /// <summary>The part that failed, such as <c>l.Sku.StartsWith("B")</c>. Spacing can differ from the original text.</summary>
        public string Part { get; }

        /// <summary>
        /// The values that part worked on, by their expression, and the current item of each enclosing lambda, by its name.
        /// They are the data itself, so take care before you log them.
        /// </summary>
        public IReadOnlyDictionary<string, object?> Values { get; }

        public override string ToString() => Message;
    }
}
