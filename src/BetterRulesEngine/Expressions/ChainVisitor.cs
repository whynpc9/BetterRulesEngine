using System.Collections.Generic;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace BetterRulesEngine
{
    /// <summary>
    /// A visitor for whole expressions. It does not recurse into the left side of operators, as <c>a || b || c || ...</c> can
    /// have thousands of terms, each nested in the left side of the next.
    /// </summary>
    internal abstract class ChainVisitor : ExpressionVisitor
    {
        public override Expression? Visit(Expression? node)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            return node is DynamicExpression dynamic ? VisitDynamicMember(dynamic) : base.Visit(node);
        }

        /// <summary>Not VisitDynamic, which is only called on .NET Framework. Elsewhere such nodes would be reduced to a call site.</summary>
        protected virtual Expression VisitDynamicMember(DynamicExpression node) => node.Update(Visit(node.Arguments));

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (!(node.Left is BinaryExpression))
            {
                return node.Update(Visit(node.Left)!, VisitAndConvert(node.Conversion, nameof(VisitBinary)), Visit(node.Right)!);
            }

            var chain = new Stack<BinaryExpression>();
            Expression left = node;
            while (left is BinaryExpression binary)
            {
                chain.Push(binary);
                left = binary.Left;
            }

            var result = Visit(left)!;
            while (chain.Count > 0)
            {
                var binary = chain.Pop();
                result = binary.Update(result, VisitAndConvert(binary.Conversion, nameof(VisitBinary)), Visit(binary.Right)!);
            }

            return result;
        }
    }
}
