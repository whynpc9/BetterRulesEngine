using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace BetterRulesEngine
{
    /// <summary>
    /// Moves the condition of <c>Where</c> or projection of <c>Select</c> into the call that follows, and lowers
    /// constant-array <c>Contains</c> and constant <see cref="ExpressionUtils.CheckContains"/> calls into inline
    /// comparisons or pre-built <see cref="HashSet{T}"/> lookups. Results, exceptions and evaluation order stay the same.
    /// </summary>
    internal sealed class WhereMerger : ChainVisitor
    {
        private static readonly MethodInfo AnyMethod = GetPredicateMethod(nameof(Enumerable.Any));
        private static readonly MethodInfo CountMethod = GetPredicateMethod(nameof(Enumerable.Count));
        private static readonly MethodInfo FirstOrDefaultMethod = GetPredicateMethod(nameof(Enumerable.FirstOrDefault));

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
        private static readonly MethodInfo CheckContainsMethod = typeof(ExpressionUtils).GetMethod(nameof(ExpressionUtils.CheckContains))!;
        private static readonly MethodInfo StringEqualsOrdinalMethod = typeof(string).GetMethod(nameof(string.Equals), new[] { typeof(string), typeof(string), typeof(StringComparison) })!;
        private static readonly MethodInfo StringHashSetContains = typeof(HashSet<string>).GetMethod(nameof(HashSet<string>.Contains), new[] { typeof(string) })!;
        private static readonly MethodInfo LowerTypedContainsMethod = typeof(WhereMerger).GetMethod(nameof(LowerTypedContains), BindingFlags.NonPublic | BindingFlags.Static)!;

        private static readonly MethodInfo InString2 = typeof(InSet).GetMethod(nameof(InSet.HasString), new[] { typeof(string), typeof(string), typeof(string) })!;
        private static readonly MethodInfo InString3 = typeof(InSet).GetMethod(nameof(InSet.HasString), new[] { typeof(string), typeof(string), typeof(string), typeof(string) })!;
        private static readonly MethodInfo InString4 = typeof(InSet).GetMethod(nameof(InSet.HasString), new[] { typeof(string), typeof(string), typeof(string), typeof(string), typeof(string) })!;
        private static readonly MethodInfo InGeneric1 = typeof(InSet).GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == nameof(InSet.Has) && m.GetParameters().Length == 2);
        private static readonly MethodInfo InGeneric2 = typeof(InSet).GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == nameof(InSet.Has) && m.GetParameters().Length == 3);
        private static readonly MethodInfo InGeneric3 = typeof(InSet).GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == nameof(InSet.Has) && m.GetParameters().Length == 4);
        private static readonly MethodInfo InGeneric4 = typeof(InSet).GetMethods(BindingFlags.Public | BindingFlags.Static).Single(m => m.Name == nameof(InSet.Has) && m.GetParameters().Length == 5);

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
            if (LowerContains(call) is { } lowered) return lowered;
            if (MergeSelect(call) is { } fromSelect)
            {
                return fromSelect is MethodCallExpression merged ? MergeWhere(merged) ?? merged : fromSelect;
            }

            return MergeWhere(call) ?? call;
        }

        private static Expression? LowerContains(MethodCallExpression call)
        {
            if (call.Method == CheckContainsMethod && call.Arguments.Count == 2 &&
                call.Arguments[1] is ConstantExpression valListConst)
            {
                return LowerCheckContains(call.Arguments[0], valListConst.Value as string);
            }

            NewArrayExpression? newArr = null;
            Expression? target = null;
            Type? elemType = null;

            if (call.Method.DeclaringType == typeof(Enumerable) && call.Method.Name == nameof(Enumerable.Contains) &&
                call.Arguments.Count == 2 && call.Arguments[0] is NewArrayExpression { NodeType: ExpressionType.NewArrayInit } staticArr)
            {
                newArr = staticArr;
                target = call.Arguments[1];
                elemType = call.Method.GetGenericArguments()[0];
            }
            else if (call.Object is NewArrayExpression { NodeType: ExpressionType.NewArrayInit } instArr &&
                call.Method.Name == nameof(ICollection<int>.Contains) && call.Arguments.Count == 1)
            {
                newArr = instArr;
                target = call.Arguments[0];
                elemType = instArr.Type.GetElementType();
            }

            if (newArr == null || target == null || elemType == null ||
                newArr.Type.GetElementType() != elemType || target.Type != elemType ||
                !IsSupportedContainsType(elemType))
            {
                return null;
            }

            var items = newArr.Expressions;
            for (var i = 0; i < items.Count; i++)
            {
                if (!(items[i] is ConstantExpression)) return null;
            }

            if (elemType == typeof(string))
            {
                var unique = new List<string?>(items.Count);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var hasNull = false;
                for (var i = 0; i < items.Count; i++)
                {
                    var s = (string?)((ConstantExpression)items[i]).Value;
                    if (s == null)
                    {
                        if (!hasNull) { hasNull = true; unique.Add(null); }
                    }
                    else if (seen.Add(s))
                    {
                        unique.Add(s);
                    }
                }

                return BuildStringContains(target, unique);
            }

            return (Expression)LowerTypedContainsMethod.MakeGenericMethod(elemType).Invoke(null, new object[] { target, newArr })!;
        }

        private static bool IsSupportedContainsType(Type type) =>
            type == typeof(string) ||
            (type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr)) ||
            type.IsEnum || type == typeof(decimal);

        private static Expression LowerCheckContains(Expression target, string? valList)
        {
            var tokens = new List<string?>();
            if (!string.IsNullOrEmpty(valList))
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var list = valList!;
                var start = 0;
                while (start <= list.Length)
                {
                    var comma = list.IndexOf(',', start);
                    var end = comma < 0 ? list.Length : comma;
                    if (end > start)
                    {
                        var token = list.Substring(start, end - start);
                        if (seen.Add(token)) tokens.Add(token);
                    }

                    if (comma < 0) break;
                    start = comma + 1;
                }
            }

            // Every token in `tokens` is non-empty, so null and "" automatically evaluate to false.
            return BuildStringContains(target, tokens);
        }

        private static Expression BuildStringContains(Expression target, List<string?> values)
        {
            switch (values.Count)
            {
                case 0:
                    return Expression.Block(target, Expression.Constant(false));
                case 1:
                    return Expression.Call(StringEqualsOrdinalMethod, target,
                        Expression.Constant(values[0], typeof(string)), Expression.Constant(StringComparison.Ordinal));
                case 2:
                    return Expression.Call(InString2, target,
                        Expression.Constant(values[0], typeof(string)), Expression.Constant(values[1], typeof(string)));
                case 3:
                    return Expression.Call(InString3, target,
                        Expression.Constant(values[0], typeof(string)), Expression.Constant(values[1], typeof(string)),
                        Expression.Constant(values[2], typeof(string)));
                case 4:
                    return Expression.Call(InString4, target,
                        Expression.Constant(values[0], typeof(string)), Expression.Constant(values[1], typeof(string)),
                        Expression.Constant(values[2], typeof(string)), Expression.Constant(values[3], typeof(string)));
                default:
                    var set = new HashSet<string>(StringComparer.Ordinal);
                    for (var i = 0; i < values.Count; i++) set.Add(values[i]!);
                    return Expression.Call(Expression.Constant(set, typeof(HashSet<string>)), StringHashSetContains, target);
            }
        }

        private static Expression LowerTypedContains<T>(Expression target, NewArrayExpression array)
        {
            var items = array.Expressions;
            var unique = new List<T>(items.Count);
            var set = new HashSet<T>(EqualityComparer<T>.Default);
            for (var i = 0; i < items.Count; i++)
            {
                var v = (T)((ConstantExpression)items[i]).Value!;
                if (set.Add(v)) unique.Add(v);
            }

            switch (unique.Count)
            {
                case 0:
                    return Expression.Block(target, Expression.Constant(false));
                case 1:
                {
                    var v0 = unique[0];
                    if ((v0 is double d && double.IsNaN(d)) || (v0 is float f && float.IsNaN(f)))
                    {
                        return Expression.Call(InGeneric1.MakeGenericMethod(typeof(T)), target, Expression.Constant(v0, typeof(T)));
                    }

                    return Expression.Equal(target, Expression.Constant(v0, typeof(T)));
                }
                case 2:
                    return Expression.Call(InGeneric2.MakeGenericMethod(typeof(T)), target,
                        Expression.Constant(unique[0], typeof(T)), Expression.Constant(unique[1], typeof(T)));
                case 3:
                    return Expression.Call(InGeneric3.MakeGenericMethod(typeof(T)), target,
                        Expression.Constant(unique[0], typeof(T)), Expression.Constant(unique[1], typeof(T)),
                        Expression.Constant(unique[2], typeof(T)));
                case 4:
                    return Expression.Call(InGeneric4.MakeGenericMethod(typeof(T)), target,
                        Expression.Constant(unique[0], typeof(T)), Expression.Constant(unique[1], typeof(T)),
                        Expression.Constant(unique[2], typeof(T)), Expression.Constant(unique[3], typeof(T)));
                default:
                    var contains = typeof(HashSet<T>).GetMethod(nameof(HashSet<T>.Contains), new[] { typeof(T) })!;
                    return Expression.Call(Expression.Constant(set, typeof(HashSet<T>)), contains, target);
            }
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
                // Do NOT fuse 1-arg First/Single/SingleOrDefault (different exception messages) or
                // Last/LastOrDefault (2-arg scans IList<T>/T[] backward instead of forward).
                switch (call.Method.Name)
                {
                    case nameof(Enumerable.Any): return Expression.Call(AnyMethod.MakeGenericMethod(item.Type), source, condition);
                    case nameof(Enumerable.Count): return Expression.Call(CountMethod.MakeGenericMethod(item.Type), source, condition);
                    case nameof(Enumerable.FirstOrDefault): return Expression.Call(FirstOrDefaultMethod.MakeGenericMethod(item.Type), source, condition);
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

        private static Expression WrapReadAsWhere(Expression source, Type itemType)
        {
            var srcType = source.Type;
            if (srcType.IsArray) return source;
            if (IsReadAsWhereCall(source, itemType, out _)) return source;

            // A concrete class other than object and outside List<T>'s hierarchy can never be a List<T> subclass at runtime.
            if (srcType.IsClass && srcType != typeof(object) &&
                !typeof(List<>).MakeGenericType(itemType).IsAssignableFrom(srcType))
            {
                return source;
            }

            return Expression.Call(ReadAsWhereMethod.MakeGenericMethod(itemType), source);
        }

        internal static bool IsReadAsWhereCall(Expression expr, Type itemType, out Expression inner)
        {
            if (expr is MethodCallExpression { Method: { Name: nameof(ReadAsWhere) }, Arguments: { Count: 1 } } call &&
                call.Method.DeclaringType == typeof(WhereMerger) &&
                call.Method.GetGenericArguments()[0] == itemType)
            {
                inner = call.Arguments[0];
                return true;
            }

            inner = null!;
            return false;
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
        /// Where and Select read a list of a derived class as the list it is, but other methods use the enumerator that class may define.
        /// </summary>
        public static IEnumerable<T> ReadAsWhere<T>(IEnumerable<T> source) =>
            source is List<T> && source.GetType() != typeof(List<T>) ? source.Where(_ => true) : source;

        internal static MethodInfo GetReadAsWhereMethod(Type itemType) => ReadAsWhereMethod.MakeGenericMethod(itemType);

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

    /// <summary>Inlineable small-set membership helpers emitted by <see cref="WhereMerger"/> for N = 1..4 constants.</summary>
    internal static class InSet
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasString(string? value, string? a, string? b) =>
            string.Equals(value, a, StringComparison.Ordinal) ||
            string.Equals(value, b, StringComparison.Ordinal);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasString(string? value, string? a, string? b, string? c) =>
            string.Equals(value, a, StringComparison.Ordinal) ||
            string.Equals(value, b, StringComparison.Ordinal) ||
            string.Equals(value, c, StringComparison.Ordinal);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool HasString(string? value, string? a, string? b, string? c, string? d) =>
            string.Equals(value, a, StringComparison.Ordinal) ||
            string.Equals(value, b, StringComparison.Ordinal) ||
            string.Equals(value, c, StringComparison.Ordinal) ||
            string.Equals(value, d, StringComparison.Ordinal);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Has<T>(T value, T a) =>
            EqualityComparer<T>.Default.Equals(value, a);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Has<T>(T value, T a, T b) =>
            EqualityComparer<T>.Default.Equals(value, a) ||
            EqualityComparer<T>.Default.Equals(value, b);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Has<T>(T value, T a, T b, T c) =>
            EqualityComparer<T>.Default.Equals(value, a) ||
            EqualityComparer<T>.Default.Equals(value, b) ||
            EqualityComparer<T>.Default.Equals(value, c);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Has<T>(T value, T a, T b, T c, T d) =>
            EqualityComparer<T>.Default.Equals(value, a) ||
            EqualityComparer<T>.Default.Equals(value, b) ||
            EqualityComparer<T>.Default.Equals(value, c) ||
            EqualityComparer<T>.Default.Equals(value, d);
    }
}
