using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace BetterRulesEngine
{
    /// <summary>
    /// Moves the condition of <c>Where</c> into the call that follows, which saves an enumerator and can be compiled as one
    /// loop: <c>lines.Where(l => l.IsGift).Any()</c> becomes <c>lines.Any(l => l.IsGift)</c>. Results, exceptions and the
    /// order in which conditions run stay the same.
    /// </summary>
    internal sealed class WhereMerger : ChainVisitor
    {
        private static readonly MethodInfo AnyMethod = GetMethod(nameof(Enumerable.Any));
        private static readonly MethodInfo CountMethod = GetMethod(nameof(Enumerable.Count));
        private static readonly MethodInfo ReadAsWhereMethod = typeof(WhereMerger).GetMethod(nameof(ReadAsWhere))!;

        private readonly IReadOnlyList<Slot> _slots;

        private WhereMerger(IReadOnlyList<Slot> slots) => _slots = slots;

        public static Expression Merge(Expression body, IReadOnlyList<Slot> slots)
        {
            try
            {
                return new WhereMerger(slots).Visit(body)!;
            }
            catch (InsufficientExecutionStackException)
            {
                return body;
            }
        }

        protected override Expression VisitUnary(UnaryExpression node) =>
            node.NodeType == ExpressionType.Quote ? node : base.VisitUnary(node); // IQueryable needs the tree itself

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            var visited = base.VisitMethodCall(node);
            return visited is MethodCallExpression call ? Merge(call) ?? call : visited;
        }

        private Expression? Merge(MethodCallExpression call)
        {
            if (call.Method.DeclaringType != typeof(Enumerable) || call.Arguments.Count == 0 || call.Arguments.Count > 2 ||
                !(call.Arguments[0] is MethodCallExpression { Method: { Name: nameof(Enumerable.Where) } } where) ||
                where.Method.DeclaringType != typeof(Enumerable) || !(AsLambda(where.Arguments[1]) is { } condition))
            {
                return null;
            }

            // A list of a derived type can be passed on as one of its base type, but its items then have another type here.
            var item = condition.Parameters[0];
            var types = call.Method.GetGenericArguments();
            if (types.Length != 1 || types[0] != item.Type) return null;

            var source = where.Arguments[0];
            if (!source.Type.IsArray && !(source is MethodCallExpression { Method: { Name: nameof(ReadAsWhere) } } read && read.Method.DeclaringType == typeof(WhereMerger)))
            {
                source = Expression.Call(ReadAsWhereMethod.MakeGenericMethod(item.Type), source);
            }

            if (call.Arguments.Count == 1)
            {
                switch (call.Method.Name)
                {
                    case nameof(Enumerable.Any): return Expression.Call(AnyMethod.MakeGenericMethod(item.Type), source, condition);
                    case nameof(Enumerable.Count): return Expression.Call(CountMethod.MakeGenericMethod(item.Type), source, condition);
                    default: return null;
                }
            }

            if (!(AsLambda(call.Arguments[1]) is { } next) || !CanShareItem(condition, next)) return null;
            var second = new Replacer(next.Parameters[0], item).Visit(next.Body)!;
            Expression body;
            switch (call.Method.Name)
            {
                case nameof(Enumerable.Where):
                case nameof(Enumerable.Any):
                case nameof(Enumerable.Count):
                    body = Expression.AndAlso(condition.Body, second);
                    break;
                case nameof(Enumerable.All):
                    body = Expression.OrElse(Expression.Not(condition.Body), second);
                    break;
                case nameof(Enumerable.Sum):
                    // Adding zero, or for nullable types null, changes no sum. FastCompiler skips it.
                    body = Expression.Condition(condition.Body, second, Expression.Default(next.ReturnType));
                    break;
                default:
                    return null;
            }

            return Expression.Call(call.Method, source, Expression.Lambda(next.Type, body, item));
        }

        /// <summary>
        /// A lambda that needs more than one variable of the lambdas around it is slower than two that need one each. And a
        /// struct that can change must be a fresh copy in each of them.
        /// </summary>
        private bool CanShareItem(LambdaExpression first, LambdaExpression second)
        {
            if (FrameLambda.IsMutableValueType(first.Parameters[0].Type)) return false;
            var ofFirst = FrameLambda.FreeVariables.Of(first);
            var ofSecond = FrameLambda.FreeVariables.Of(second);
            if (ofFirst.HasAssignment || ofSecond.HasAssignment) return false;
            var free = new HashSet<ParameterExpression>(ofFirst.Free);
            free.UnionWith(ofSecond.Free);
            return !free.Any(p => FrameLambda.IsMutableValueType(p.Type)) && free.Count(p => _slots.All(s => s.Parameter != p)) <= 1;
        }

        /// <summary>
        /// Where reads a list of a derived class as the list it is, but other methods use the enumerator that class may define.
        /// </summary>
        public static IEnumerable<T> ReadAsWhere<T>(IEnumerable<T> source) =>
            source is List<T> && source.GetType() != typeof(List<T>) ? source.Where(_ => true) : source;

        private static LambdaExpression? AsLambda(Expression node) => node is LambdaExpression { Parameters: { Count: 1 } } lambda ? lambda : null;

        private static MethodInfo GetMethod(string name) => typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == name && m.GetParameters().Length == 2);

        private sealed class Replacer : ChainVisitor
        {
            private readonly ParameterExpression _from;
            private readonly ParameterExpression _to;

            public Replacer(ParameterExpression from, ParameterExpression to)
            {
                _from = from;
                _to = to;
            }

            protected override Expression VisitParameter(ParameterExpression node) => node == _from ? _to : node;
        }
    }
}
