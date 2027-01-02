using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace BetterRulesEngine
{
    /// <summary>
    /// Records the inputs and members that expressions read. Every value is traced back to the inputs where possible, so
    /// <c>l.Sku</c> in a lambda, or <c>first.Sku</c> for the param <c>first = order.Lines.First()</c>, is order.Lines.Sku.
    /// </summary>
    internal sealed class ReferenceCollector : ExpressionVisitor
    {
        private static readonly Origin[] Unknown = Array.Empty<Origin>();
        private static readonly ConditionalWeakTable<Type, StrongBox<Type?>> ItemTypes =
            new ConditionalWeakTable<Type, StrongBox<Type?>>();

        private readonly HashSet<ParameterExpression> _inputs;
        private readonly Dictionary<ParameterExpression, Expression> _params = new Dictionary<ParameterExpression, Expression>();
        private readonly Dictionary<ParameterExpression, Origin[]> _lambdaParameters = new Dictionary<ParameterExpression, Origin[]>();
        private readonly Dictionary<Expression, Origin[]> _originCache = new Dictionary<Expression, Origin[]>();
        private readonly HashSet<ParameterExpression> _visitedParams = new HashSet<ParameterExpression>();

        public ReferenceCollector(IEnumerable<Slot> inputs) => _inputs = new HashSet<ParameterExpression>(inputs.Select(s => s.Parameter));

        public HashSet<string> Inputs { get; } = new HashSet<string>();
        public HashSet<string> Members { get; } = new HashSet<string>();

        /// <summary>Makes a param known. What it reads only counts once something uses it.</summary>
        public void AddParam(Slot slot, Expression value)
        {
            _params[slot.Parameter] = value;
            _originCache.Remove(slot.Parameter);
        }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            if (_inputs.Contains(node)) Inputs.Add(node.Name!);
            else if (_params.TryGetValue(node, out var value) && _visitedParams.Add(node)) Visit(value);
            return node;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            if (!IsNullableMember(node) && !IsGroupKey(node))
            {
                foreach (var origin in GetOrigins(node)) Members.Add(origin.Path);
            }

            return base.VisitMember(node);
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            TraceLambdaParameters(node);
            return base.VisitMethodCall(node);
        }

        /// <summary>The inputs or members a value may come from. A sequence and its items have the same origin.</summary>
        private Origin[] GetOrigins(Expression? node)
        {
            if (node == null) return Unknown;
            if (_originCache.TryGetValue(node, out var cached)) return cached;

            Origin[] result;
            switch (node)
            {
                case ParameterExpression parameter:
                    if (_inputs.Contains(parameter)) result = new[] { new Origin(parameter.Name!) };
                    else if (_params.TryGetValue(parameter, out var value)) result = GetOrigins(value);
                    else return _lambdaParameters.TryGetValue(parameter, out var origins) ? origins : Unknown;
                    break;
                case MemberExpression member:
                    var owners = GetOrigins(member.Expression);
                    if (IsNullableMember(member)) result = owners;
                    else if (IsGroupKey(member)) result = MergeOrigins(owners.SelectMany(o => GetOrigins(o.GroupKey)));
                    else if (owners.Length == 0) result = Unknown;
                    else if (owners.Length == 1) result = new[] { new Origin(owners[0].Path + "." + member.Member.Name) };
                    else
                    {
                        var projected = new Origin[owners.Length];
                        for (var i = 0; i < owners.Length; i++) projected[i] = new Origin(owners[i].Path + "." + member.Member.Name);
                        result = Deduplicate(projected);
                    }
                    break;
                case UnaryExpression unary when unary.NodeType == ExpressionType.Convert || unary.NodeType == ExpressionType.TypeAs:
                    result = GetOrigins(unary.Operand);
                    break;
                case ConditionalExpression conditional:
                    result = CombineOrigins(GetOrigins(conditional.IfTrue), GetOrigins(conditional.IfFalse));
                    break;
                case BinaryExpression coalesce when coalesce.NodeType == ExpressionType.Coalesce:
                    result = CombineOrigins(GetOrigins(coalesce.Left), GetOrigins(coalesce.Right));
                    break;
                case BinaryExpression index when index.NodeType == ExpressionType.ArrayIndex:
                    result = GetOrigins(index.Left);
                    break;
                case IndexExpression index:
                    result = GetOrigins(index.Object);
                    break;
                case MethodCallExpression call:
                    result = GetOrigins(call);
                    break;
                default:
                    return Unknown;
            }

            _originCache[node] = result;
            return result;
        }

        private Origin[] GetOrigins(MethodCallExpression call)
        {
            if (call.Object != null && call.Method.IsSpecialName && call.Method.Name.StartsWith("get_", StringComparison.Ordinal))
            {
                return GetOrigins(call.Object); // an indexer
            }

            var source = call.Object ?? call.Arguments.FirstOrDefault();
            var item = source == null ? null : GetItemType(source.Type);
            if (item == null) return Unknown;

            var selectors = call.Arguments.Select(AsLambda).Where(l => l?.Parameters.Count == 1).ToList();
            switch (call.Method.Name)
            {
                case "Select":
                case "SelectMany":
                    TraceLambdaParameters(call);
                    return GetOrigins(selectors.LastOrDefault()?.Body);
                case "GroupBy" when selectors.Count > 0:
                    TraceLambdaParameters(call);
                    var items = selectors.Count > 1 ? selectors[1]!.Body : source;
                    var itemOrigins = GetOrigins(items);
                    if (itemOrigins.Length == 0) return Unknown;
                    var groupKey = selectors[0]!.Body;
                    var grouped = new Origin[itemOrigins.Length];
                    for (var i = 0; i < itemOrigins.Length; i++) grouped[i] = new Origin(itemOrigins[i].Path, groupKey);
                    return Deduplicate(grouped);
            }

            // First(), Where(...), OrderBy(...), Concat(...): still an item, or items, of the sequences.
            if (call.Type != item && GetItemType(call.Type) != item) return Unknown;
            return MergeOrigins(call.Arguments.Prepend(source!).Distinct()
                .Where(a => a == source || GetItemType(a.Type) == item || a.Type == item)
                .SelectMany(GetOrigins));
        }

        private static Origin[] CombineOrigins(Origin[] left, Origin[] right)
        {
            if (left.Length == 0) return right;
            if (right.Length == 0) return left;
            if (left.Length == 1 && right.Length == 1 && SameOrigin(left[0], right[0])) return left;

            var total = left.Length + right.Length;
            if (total <= 8)
            {
                var list = new List<Origin>(total);
                for (var i = 0; i < left.Length; i++) list.Add(left[i]);
                for (var i = 0; i < right.Length; i++)
                {
                    var candidate = right[i];
                    var dup = false;
                    for (var j = 0; j < list.Count; j++)
                    {
                        if (SameOrigin(list[j], candidate)) { dup = true; break; }
                    }

                    if (!dup) list.Add(candidate);
                }

                return list.Count == left.Length ? left : list.ToArray();
            }

            var seen = new HashSet<(string, Expression?)>();
            var merged = new List<Origin>(total);
            for (var i = 0; i < left.Length; i++)
            {
                if (seen.Add((left[i].Path, left[i].GroupKey))) merged.Add(left[i]);
            }

            for (var i = 0; i < right.Length; i++)
            {
                if (seen.Add((right[i].Path, right[i].GroupKey))) merged.Add(right[i]);
            }

            return merged.ToArray();
        }

        private static Origin[] MergeOrigins(IEnumerable<Origin> origins)
        {
            var seen = new HashSet<(string, Expression?)>();
            List<Origin>? list = null;
            foreach (var origin in origins)
            {
                if (seen.Add((origin.Path, origin.GroupKey)))
                {
                    (list ??= new List<Origin>()).Add(origin);
                }
            }

            return list == null ? Unknown : list.ToArray();
        }

        private static Origin[] Deduplicate(Origin[] origins)
        {
            if (origins.Length <= 1) return origins;
            var seen = new HashSet<(string, Expression?)>();
            var write = 0;
            for (var i = 0; i < origins.Length; i++)
            {
                if (seen.Add((origins[i].Path, origins[i].GroupKey))) origins[write++] = origins[i];
            }

            if (write == origins.Length) return origins;
            var trimmed = new Origin[write];
            Array.Copy(origins, trimmed, write);
            return trimmed;
        }

        private static bool SameOrigin(Origin a, Origin b) =>
            ReferenceEquals(a.GroupKey, b.GroupKey) && string.Equals(a.Path, b.Path, StringComparison.Ordinal);

        /// <summary>Lambda parameters stand for items of a sequence that is passed to the same method.</summary>
        private void TraceLambdaParameters(MethodCallExpression call)
        {
            foreach (var parameter in call.Arguments.Select(AsLambda).Where(l => l != null).SelectMany(l => l!.Parameters))
            {
                if (_lambdaParameters.ContainsKey(parameter)) continue;
                var source = call.Arguments.Prepend(call.Object!).FirstOrDefault(a => a != null && GetItemType(a.Type) == parameter.Type);
                _lambdaParameters[parameter] = GetOrigins(source);
            }
        }

        private static LambdaExpression? AsLambda(Expression argument) =>
            (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : argument) as LambdaExpression;

        private static bool IsNullableMember(MemberExpression node) =>
            node.Expression != null && Nullable.GetUnderlyingType(node.Expression.Type) != null;

        private static bool IsGroupKey(MemberExpression node) =>
            node.Member.Name == "Key" && node.Expression is { Type: { IsGenericType: true } type } &&
            type.GetGenericTypeDefinition() == typeof(IGrouping<,>);

        public static Type? GetItemType(Type type)
        {
            if (type == typeof(string) || type.IsPrimitive) return null;
            if (type.IsArray)
            {
                var elem = type.GetElementType()!;
                return type.GetArrayRank() == 1 && type == elem.MakeArrayType() ? elem : null;
            }

            if (type.IsGenericType)
            {
                var def = type.GetGenericTypeDefinition();
                if (def == typeof(List<>) || def == typeof(IEnumerable<>) || def == typeof(IList<>) ||
                    def == typeof(IReadOnlyList<>) || def == typeof(ICollection<>) || def == typeof(IReadOnlyCollection<>) ||
                    def == typeof(HashSet<>))
                {
                    return type.GetGenericArguments()[0];
                }
            }

            if (ItemTypes.TryGetValue(type, out var box)) return box.Value;
            return ItemTypes.GetValue(type, t => new StrongBox<Type?>(FindItemType(t))).Value;
        }

        private static Type? FindItemType(Type type)
        {
            if (type.IsInterface && type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            {
                return type.GetGenericArguments()[0];
            }

            var interfaces = type.GetInterfaces();
            for (var i = 0; i < interfaces.Length; i++)
            {
                var iface = interfaces[i];
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                {
                    return iface.GetGenericArguments()[0];
                }
            }

            return null;
        }

        private sealed class Origin
        {
            public Origin(string path, Expression? groupKey = null)
            {
                Path = path;
                GroupKey = groupKey;
            }

            public string Path { get; }

            /// <summary>For groups: what their Key was computed from.</summary>
            public Expression? GroupKey { get; }
        }
    }
}
