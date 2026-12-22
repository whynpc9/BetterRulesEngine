using System.Collections.Generic;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace BetterRulesEngine
{
    /// <summary>
    /// Gives lambda parameters the names they have in the text, as the parser drops them. Lambdas are in the same order in
    /// both. If their numbers differ, as with <c>order.Lines.Any(IsGift)</c>, which has no name, nothing is changed.
    /// </summary>
    internal sealed class LambdaNames : ExpressionVisitor
    {
        // Text and char literals come first, so that an arrow in one of them is skipped.
        private static readonly Regex Lambda = new Regex(@"""(?:\\.|[^""\\])*""|'(?:\\.|[^'\\])*'|(?<![\w@])(?<name>[\w@]+)\s*=>",
            RegexOptions.CultureInvariant | RegexOptions.Singleline);

        private readonly Queue<string> _names;
        private readonly Dictionary<ParameterExpression, ParameterExpression> _renamed = new Dictionary<ParameterExpression, ParameterExpression>();
        private bool _isMismatch;

        private LambdaNames(Queue<string> names) => _names = names;

        public static Expression Restore(Expression body, string text)
        {
            var names = new Queue<string>();
            foreach (Match match in Lambda.Matches(text))
            {
                if (match.Groups["name"].Success) names.Enqueue(match.Groups["name"].Value);
            }

            if (names.Count == 0) return body;
            var visitor = new LambdaNames(names);
            var result = visitor.Visit(body)!;
            return visitor._isMismatch || names.Count > 0 ? body : result;
        }

        public override Expression? Visit(Expression? node)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            return base.Visit(node);
        }

        protected override Expression VisitLambda<T>(Expression<T> node)
        {
            if (node.Parameters.Count == 1 && string.IsNullOrEmpty(node.Parameters[0].Name))
            {
                if (_names.Count == 0) _isMismatch = true;
                else _renamed[node.Parameters[0]] = Expression.Parameter(node.Parameters[0].Type, _names.Dequeue());
            }

            return base.VisitLambda(node);
        }

        protected override Expression VisitParameter(ParameterExpression node) =>
            _renamed.TryGetValue(node, out var renamed) ? renamed : node;
    }
}
