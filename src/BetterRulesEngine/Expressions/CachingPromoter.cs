using System;
using System.Collections.Concurrent;
using System.Linq.Dynamic.Core;
using System.Linq.Dynamic.Core.Parser;
using System.Linq.Expressions;

namespace BetterRulesEngine
{
    /// <summary>
    /// Remembers which types cannot be converted to which. To find the operator for <c>order.Total > 5</c>, the parser tries
    /// some twenty types of operands, and before giving up on one it goes through all methods of both types. That took most
    /// of the time to parse such an expression.
    /// </summary>
    internal sealed class CachingPromoter : ExpressionPromoter
    {
        private readonly ConcurrentDictionary<(Type From, Type To, bool Exact), bool> _impossible =
            new ConcurrentDictionary<(Type, Type, bool), bool>();

        public CachingPromoter(ParsingConfig config) : base(config) { }

        public override Expression? Promote(Expression sourceExpression, Type type, bool exact, bool convertExpression)
        {
            if (sourceExpression is LambdaExpression || type.IsGenericParameter ||
                sourceExpression is ConstantExpression constant && DependsOnValue(constant, type))
            {
                return base.Promote(sourceExpression, type, exact, convertExpression);
            }

            var key = (sourceExpression.Type, type, exact);
            if (_impossible.ContainsKey(key)) return null;
            var result = base.Promote(sourceExpression, type, exact, convertExpression);
            if (result == null) _impossible[key] = true;
            return result;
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
