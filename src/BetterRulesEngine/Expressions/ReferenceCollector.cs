using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;

namespace BetterRulesEngine
{
    /// <summary>
    /// Records the inputs and members that expressions read. Every value is traced back to the inputs where possible, so
    /// <c>l.Sku</c> in a lambda, or <c>first.Sku</c> for the param <c>first = order.Lines.First()</c>, is order.Lines.Sku.
    /// </summary>
    internal sealed class ReferenceCollector : ExpressionVisitor
    {
        private static readonly Origin[] Unknown = Array.Empty<Origin>();

        private readonly HashSet<ParameterExpression> _inputs;
        private readonly Dictionary<ParameterExpression, Expression> _params = new Dictionary<ParameterExpression, Expression>();
        private readonly Dictionary<ParameterExpression, Origin[]> _lambdaParameters = new Dictionary<ParameterExpression, Origin[]>();
        private readonly HashSet<ParameterExpression> _visitedParams = new HashSet<ParameterExpression>();

        public ReferenceCollector(IEnumerable<Slot> inputs) => _inputs = new HashSet<ParameterExpression>(inputs.Select(s => s.Parameter));

        public HashSet<string> Inputs { get; } = new HashSet<string>();
        public HashSet<string> Members { get; } = new HashSet<string>();

        /// <summary>Makes a param known. What it reads only counts once something uses it.</summary>
        public void AddParam(Slot slot, Expression value) => _params[slot.Parameter] = value;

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
        private IReadOnlyCollection<Origin> GetOrigins(Expression? node)
        {
            switch (node)
            {
                case ParameterExpression parameter:
                    if (_inputs.Contains(parameter)) return new[] { new Origin(parameter.Name!) };
                    if (_params.TryGetValue(parameter, out var value)) return GetOrigins(value);
                    return _lambdaParameters.TryGetValue(parameter, out var origins) ? origins : Unknown;
                case MemberExpression member:
                    var owners = GetOrigins(member.Expression);
                    if (IsNullableMember(member)) return owners;
                    if (IsGroupKey(member)) return owners.SelectMany(o => GetOrigins(o.GroupKey)).ToArray();
                    return owners.Select(o => new Origin(o.Path + "." + member.Member.Name)).ToArray();
                case UnaryExpression unary when unary.NodeType == ExpressionType.Convert || unary.NodeType == ExpressionType.TypeAs:
                    return GetOrigins(unary.Operand);
                case ConditionalExpression conditional:
                    return GetOrigins(conditional.IfTrue).Concat(GetOrigins(conditional.IfFalse)).ToArray();
                case BinaryExpression coalesce when coalesce.NodeType == ExpressionType.Coalesce:
                    return GetOrigins(coalesce.Left).Concat(GetOrigins(coalesce.Right)).ToArray();
                case BinaryExpression index when index.NodeType == ExpressionType.ArrayIndex:
                    return GetOrigins(index.Left);
                case IndexExpression index:
                    return GetOrigins(index.Object);
                case MethodCallExpression call:
                    return GetOrigins(call);
                default:
                    return Unknown;
            }
        }

        private IReadOnlyCollection<Origin> GetOrigins(MethodCallExpression call)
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
                    return GetOrigins(items).Select(o => new Origin(o.Path, selectors[0]!.Body)).ToArray();
            }

            // First(), Where(...), OrderBy(...), Concat(...): still an item, or items, of the sequences.
            if (call.Type != item && GetItemType(call.Type) != item) return Unknown;
            return call.Arguments.Prepend(source!).Distinct().Where(a => a == source || GetItemType(a.Type) == item || a.Type == item)
                .SelectMany(GetOrigins).ToArray();
        }

        /// <summary>Lambda parameters stand for items of a sequence that is passed to the same method.</summary>
        private void TraceLambdaParameters(MethodCallExpression call)
        {
            foreach (var parameter in call.Arguments.Select(AsLambda).Where(l => l != null).SelectMany(l => l!.Parameters))
            {
                if (_lambdaParameters.ContainsKey(parameter)) continue;
                var source = call.Arguments.Prepend(call.Object!).FirstOrDefault(a => a != null && GetItemType(a.Type) == parameter.Type);
                _lambdaParameters[parameter] = GetOrigins(source).ToArray();
            }
        }

        private static LambdaExpression? AsLambda(Expression argument) =>
            (argument is UnaryExpression { NodeType: ExpressionType.Quote } quote ? quote.Operand : argument) as LambdaExpression;

        private static bool IsNullableMember(MemberExpression node) =>
            node.Expression != null && Nullable.GetUnderlyingType(node.Expression.Type) != null;

        private static bool IsGroupKey(MemberExpression node) =>
            node.Member.Name == "Key" && node.Expression is { Type: { IsGenericType: true } type } &&
            type.GetGenericTypeDefinition() == typeof(IGrouping<,>);

        private static Type? GetItemType(Type type)
        {
            if (type == typeof(string)) return null;
            return type.GetInterfaces().Append(type)
                .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))?.GetGenericArguments()[0];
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
