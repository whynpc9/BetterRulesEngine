using System;
using System.Collections.Concurrent;
using System.Linq.Dynamic.Core;
using System.Linq.Dynamic.Core.Parser;
using System.Linq.Expressions;
using System.Reflection;

namespace BetterRulesEngine
{
    /// <summary>
    /// Remembers type promotion outcomes (both impossible conversions and lossless / user-defined conversions). To find
    /// the operator for <c>order.Total > 5</c>, the parser tries some twenty types of operands, and before giving up or
    /// resolving an implicit operator it walks the methods of both types.
    /// </summary>
    internal sealed class CachingPromoter : ExpressionPromoter
    {
        private readonly ConcurrentDictionary<(Type From, Type To, bool Exact), bool> _impossible =
            new ConcurrentDictionary<(Type, Type, bool), bool>();
        private readonly ConcurrentDictionary<(Type From, Type To, bool Exact, bool Convert), CachedPromotion> _positive =
            new ConcurrentDictionary<(Type, Type, bool, bool), CachedPromotion>();

        public CachingPromoter(ParsingConfig config) : base(config) { }

        public override Expression? Promote(Expression sourceExpression, Type type, bool exact, bool convertExpression)
        {
            if (sourceExpression is LambdaExpression || type.IsGenericParameter)
            {
                return base.Promote(sourceExpression, type, exact, convertExpression);
            }

            if (sourceExpression.Type == type) return sourceExpression;

            if (sourceExpression is ConstantExpression constant)
            {
                if (DependsOnValue(constant, type)) return base.Promote(sourceExpression, type, exact, convertExpression);
                var constKey = (sourceExpression.Type, type, exact);
                if (_impossible.ContainsKey(constKey)) return null;
                var constResult = base.Promote(sourceExpression, type, exact, convertExpression);
                if (constResult == null) _impossible[constKey] = true;
                return constResult;
            }

            var key = (sourceExpression.Type, type, exact);
            if (_impossible.ContainsKey(key)) return null;

            var posKey = (sourceExpression.Type, type, exact, convertExpression);
            if (_positive.TryGetValue(posKey, out var cached))
            {
                return ApplyCached(sourceExpression, type, cached);
            }

            var result = base.Promote(sourceExpression, type, exact, convertExpression);
            if (result == null)
            {
                _impossible[key] = true;
                return null;
            }

            if (ReferenceEquals(result, sourceExpression))
            {
                _positive[posKey] = CachedPromotion.Identity;
            }
            else if (convertExpression && result is UnaryExpression u &&
                (u.NodeType == ExpressionType.Convert || u.NodeType == ExpressionType.ConvertChecked) &&
                ReferenceEquals(u.Operand, sourceExpression) && u.Type == type)
            {
                _positive[posKey] = new CachedPromotion(
                    u.NodeType == ExpressionType.ConvertChecked ? PromotionKind.ConvertChecked : PromotionKind.Convert,
                    u.Method);
            }

            return result;
        }

        private static Expression ApplyCached(Expression sourceExpression, Type type, in CachedPromotion cached)
        {
            switch (cached.Kind)
            {
                case PromotionKind.Identity:
                    return sourceExpression;
                case PromotionKind.Convert:
                    return cached.Method != null
                        ? Expression.Convert(sourceExpression, type, cached.Method)
                        : Expression.Convert(sourceExpression, type);
                case PromotionKind.ConvertChecked:
                    return cached.Method != null
                        ? Expression.ConvertChecked(sourceExpression, type, cached.Method)
                        : Expression.ConvertChecked(sourceExpression, type);
                default:
                    return sourceExpression;
            }
        }

        private enum PromotionKind : byte
        {
            Identity = 1,
            Convert = 2,
            ConvertChecked = 3,
        }

        private readonly struct CachedPromotion
        {
            public static readonly CachedPromotion Identity = new CachedPromotion(PromotionKind.Identity, null);

            public CachedPromotion(PromotionKind kind, MethodInfo? method)
            {
                Kind = kind;
                Method = method;
            }

            public PromotionKind Kind { get; }
            public MethodInfo? Method { get; }
        }

        /// <summary>Whether another value of the same type could have a different outcome: 5 fits into a byte, 500 does not.</summary>
        private static bool DependsOnValue(ConstantExpression constant, Type type)
        {
            if (constant.Value == null) return true;
            var target = Nullable.GetUnderlyingType(type) ?? type;
            switch (Type.GetTypeCode(constant.Type))
            {
                case TypeCode.Int32:
                case TypeCode.UInt32:
                case TypeCode.Int64:
                case TypeCode.UInt64:
                    var code = Type.GetTypeCode(target); // for an enum, that of its underlying type
                    return code >= TypeCode.SByte && code <= TypeCode.Decimal;
                case TypeCode.Double:
                    return target == typeof(double) || target == typeof(decimal);
                case TypeCode.String:
                    return target.IsEnum;
                default:
                    return false;
            }
        }
    }
}
