using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterRulesEngine
{
    /// <summary>What an expression reads.</summary>
    public class ExpressionReferences
    {
        internal ExpressionReferences(IEnumerable<string> inputs, IEnumerable<string> members)
        {
            Inputs = inputs.OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Members = members.OrderBy(n => n, StringComparer.Ordinal).ToArray();
        }

        /// <summary>Names of the inputs used.</summary>
        public IReadOnlyList<string> Inputs { get; }

        /// <summary>
        /// Paths of the members read, starting at an input: <c>order.Total</c>. Items of a collection share its path,
        /// so <c>order.Lines.Any(l => l.Sku == "A")</c> reads <c>order.Lines</c> and <c>order.Lines.Sku</c>. What is read
        /// from the result of a method, other than an item of a collection, is not listed, nor are
        /// members that are only known from the values, such as those of an input typed as object.
        /// </summary>
        public IReadOnlyList<string> Members { get; }
    }

    /// <summary>
    /// What a rule reads: its expressions, message, output, actions and child rules together. A param counts as what it
    /// was computed from, if the rule uses it.
    /// </summary>
    public sealed class RuleReferences : ExpressionReferences
    {
        internal RuleReferences(string ruleName, IEnumerable<string> inputs, IEnumerable<string> members, IReadOnlyList<RuleException> errors)
            : base(inputs, members)
        {
            RuleName = ruleName;
            Errors = errors;
        }

        public string RuleName { get; }

        /// <summary>Invalid expressions of the rule. What they read is not included.</summary>
        public IReadOnlyList<RuleException> Errors { get; }
    }
}
