using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace BetterRulesEngine
{
    /// <summary>
    /// Moves the condition of <c>Where</c> or projection of <c>Select</c> into the call that follows, which saves an
    /// enumerator and can be compiled as one loop: <c>lines.Where(l => l.IsGift).Any()</c> becomes
    /// <c>lines.Any(l => l.IsGift)</c> and <c>lines.Select(l => l.Position).Sum()</c> becomes
    /// <c>lines.Sum(l => l.Position)</c>. Results, exceptions and the order in which conditions run stay the same.
    /// </summary>
    internal sealed class WhereMerger : ChainVisitor
    {
        private static readonly MethodInfo AnyMethod = GetPredicateMethod(nameof(Enumerable.Any));
        private static readonly MethodInfo CountMethod = GetPredicateMethod(nameof(Enumerable.Count));
        private static readonly MethodInfo FirstMethod = GetPredicateMethod(nameof(Enumerable.First));
        private static readonly MethodInfo FirstOrDefaultMethod = GetPredicateMethod(nameof(Enumerable.FirstOrDefault));
        private static readonly MethodInfo LastMethod = GetPredicateMethod(nameof(Enumerable.Last));
        private static readonly MethodInfo LastOrDefaultMethod = GetPredicateMethod(nameof(Enumerable.LastOrDefault));
        private static readonly MethodInfo SingleMethod = GetPredicateMethod(nameof(Enumerable.Single));
        private static readonly MethodInfo SingleOrDefaultMethod = GetPredicateMethod(nameof(Enumerable.SingleOrDefault));

        private static readonly Dictionary<(string Name, Type SelectorReturn), MethodInfo> SelectorAggregates =
            typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => (m.Name == nameof(Enumerable.Sum) || m.Name == nameof(Enumerable.Average) ||
                        m.Name == nameof(Enumerable.Min) || m.Name == nameof(Enumerable.Max)) &&
                    m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 &&
                    m.GetParameters() is { Length: 2 } p &&
                    p[1].ParameterType.IsGenericType && p[1].ParameterType.GetGenericTypeDefinition() == typeof(Func<,>) &&
                    !p[1].ParameterType.GetGenericArguments()[1].IsGenericParameter)
                .ToDictionary(m => (m.Name, m.GetParameters()[1].ParameterType.GetGenericArguments()[1]));

        private static readonly MethodInfo MinGenericSelectorMethod = GetGenericSelectorMethod(nameof(Enumerable.Min));
        private static readonly MethodInfo MaxGenericSelectorMethod = GetGenericSelectorMethod(nameof(Enumerable.Max));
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
            if (!(visited is MethodCallExpression call)) return visited;
            if (MergeSelect(call) is { } fromSelect)
            {
                return fromSelect is MethodCallExpression merged ? MergeWhere(merged) ?? merged : fromSelect;
            }

            return MergeWhere(call) ?? call;
        }

        private static Expression? MergeSelect(MethodCallExpression call)
        {
            if (call.Method.DeclaringType != typeof(Enumerable) || call.Arguments.Count != 1) return null;
            var name = call.Method.Name;
            if (name != nameof(Enumerable.Sum) && name != nameof(Enumerable.Min) &&
                name != nameof(Enumerable.Max) && name != nameof(Enumerable.Average))
            {
                return null;
            }

            if (!(call.Arguments[0] is MethodCallExpression { Method: { Name: nameof(Enumerable.Select) } } select) ||
                select.Method.DeclaringType != typeof(Enumerable) || select.Arguments.Count != 2 ||
                !(AsLambda(select.Arguments[1]) is { } selector))
            {
                return null;
            }

            var selectTypes = select.Method.GetGenericArguments();
            if (selectTypes.Length != 2 || selectTypes[0] != selector.Parameters[0].Type || selectTypes[1] != selector.ReturnType)
            {
                return null;
            }

            var callSourceType = call.Method.GetParameters()[0].ParameterType;
            if (!callSourceType.IsGenericType || callSourceType.GetGenericArguments()[0] != selector.ReturnType)
            {
                return null;
            }

            MethodInfo targetMethod;
            if (SelectorAggregates.TryGetValue((name, selector.ReturnType), out var typed))
            {
                targetMethod = typed.MakeGenericMethod(selector.Parameters[0].Type);
            }
            else if (name == nameof(Enumerable.Min))
            {
                targetMethod = MinGenericSelectorMethod.MakeGenericMethod(selector.Parameters[0].Type, selector.ReturnType);
            }
            else if (name == nameof(Enumerable.Max))
            {
                targetMethod = MaxGenericSelectorMethod.MakeGenericMethod(selector.Parameters[0].Type, selector.ReturnType);
            }
            else
            {
                return null;
            }

            var source = select.Arguments[0];
            // Keep Enumerable.Where unwrapped so MergeWhere can immediately fuse Where(p).Select(s).Sum().
            if (!(source is MethodCallExpression { Method: { Name: nameof(Enumerable.Where) } } where &&
                where.Method.DeclaringType == typeof(Enumerable)))
            {
                source = WrapReadAsWhere(source, selector.Parameters[0].Type);
            }

            return Expression.Call(targetMethod, source, selector);
        }

        private Expression? MergeWhere(MethodCallExpression call)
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

            var source = WrapReadAsWhere(where.Arguments[0], item.Type);

            if (call.Arguments.Count == 1)
            {
                switch (call.Method.Name)
                {
                    case nameof(Enumerable.Any): return Expression.Call(AnyMethod.MakeGenericMethod(item.Type), source, condition);
                    case nameof(Enumerable.Count): return Expression.Call(CountMethod.MakeGenericMethod(item.Type), source, condition);
                    case nameof(Enumerable.First): return Expression.Call(FirstMethod.MakeGenericMethod(item.Type), source, condition);
                    case nameof(Enumerable.FirstOrDefault): return Expression.Call(FirstOrDefaultMethod.MakeGenericMethod(item.Type), source, condition);
                    case nameof(Enumerable.Last): return Expression.Call(LastMethod.MakeGenericMethod(item.Type), source, condition);
                    case nameof(Enumerable.LastOrDefault): return Expression.Call(LastOrDefaultMethod.MakeGenericMethod(item.Type), source, condition);
                    case nameof(Enumerable.Single): return Expression.Call(SingleMethod.MakeGenericMethod(item.Type), source, condition);
                    case nameof(Enumerable.SingleOrDefault): return Expression.Call(SingleOrDefaultMethod.MakeGenericMethod(item.Type), source, condition);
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
                case nameof(Enumerable.First):
                case nameof(Enumerable.FirstOrDefault):
                case nameof(Enumerable.Last):
                case nameof(Enumerable.LastOrDefault):
                case nameof(Enumerable.Single):
                case nameof(Enumerable.SingleOrDefault):
                    if (next.ReturnType != typeof(bool)) return null;
                    body = Expression.AndAlso(condition.Body, second);
                    break;
                case nameof(Enumerable.All):
                    if (next.ReturnType != typeof(bool)) return null;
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

        private static Expression WrapReadAsWhere(Expression source, Type itemType) =>
            !source.Type.IsArray &&
            !(source is MethodCallExpression { Method: { Name: nameof(ReadAsWhere) } } read && read.Method.DeclaringType == typeof(WhereMerger))
                ? Expression.Call(ReadAsWhereMethod.MakeGenericMethod(itemType), source)
                : source;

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
        /// Where and Select read a list of a derived class as the list it is, but other methods use the enumerator that class may define.
        /// </summary>
        public static IEnumerable<T> ReadAsWhere<T>(IEnumerable<T> source) =>
            source is List<T> && source.GetType() != typeof(List<T>) ? source.Where(_ => true) : source;

        private static LambdaExpression? AsLambda(Expression node) => node is LambdaExpression { Parameters: { Count: 1 } } lambda ? lambda : null;

        private static MethodInfo GetPredicateMethod(string name) => typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == name && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1 &&
                m.GetParameters() is { Length: 2 } p &&
                p[1].ParameterType.IsGenericType && p[1].ParameterType.GetGenericTypeDefinition() == typeof(Func<,>));

        private static MethodInfo GetGenericSelectorMethod(string name) => typeof(Enumerable).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Single(m => m.Name == name && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 2 &&
                m.GetParameters() is { Length: 2 } p &&
                p[1].ParameterType.IsGenericType && p[1].ParameterType.GetGenericTypeDefinition() == typeof(Func<,>));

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
