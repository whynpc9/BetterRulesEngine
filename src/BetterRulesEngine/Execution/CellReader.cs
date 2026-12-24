using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;

namespace BetterRulesEngine
{
    /// <summary>
    /// Finds the values at which the outcome of a condition on one column can change. That is only known if the condition is
    /// made of comparisons of the column with fixed values, whatever way they are written and combined.
    /// </summary>
    internal sealed class CellReader
    {
        private static readonly HashSet<Type> ValueTypes = new HashSet<Type> { typeof(decimal), typeof(DateTime), typeof(DateTimeOffset), typeof(TimeSpan) };

        private readonly ParameterExpression _column;

        /// <param name="column">Stands for the value of the column.</param>
        public CellReader(ParameterExpression column) => _column = column;

        /// <summary>The values the column is compared with, other than null.</summary>
        public List<object> Values { get; } = new List<object>();

        /// <summary>Returns false if the condition depends on anything else.</summary>
        public bool TryRead(Expression condition)
        {
            if (IsBool(_column)) return IsFixed(condition, true); // both values will be tried, so where the outcome changes does not matter
            switch (condition)
            {
                case ConstantExpression _:
                    return true;
                case UnaryExpression unary when unary.NodeType == ExpressionType.Not || unary.NodeType == ExpressionType.Convert:
                    return IsBool(unary.Operand) && TryRead(unary.Operand);
                case ConditionalExpression conditional when IsBool(conditional):
                    return TryRead(conditional.Test) && TryRead(conditional.IfTrue) && TryRead(conditional.IfFalse);
                case BinaryExpression binary when IsBool(binary.Left) && IsBool(binary.Right):
                    return TryRead(binary.Left) && TryRead(binary.Right);
                case BinaryExpression binary when IsComparison(binary.NodeType):
                    return IsFixed(binary.Right, false)
                        ? IsFixed(binary.Left, false) || IsColumn(binary.Left) && AddValue(binary.Right)
                        : IsFixed(binary.Left, false) && IsColumn(binary.Right) && AddValue(binary.Left);
                default:
                    return false;
            }
        }

        private bool AddValue(Expression node)
        {
            object? value;
            try
            {
                value = node is ConstantExpression constant
                    ? constant.Value
                    : Expression.Lambda<Func<object?>>(Expression.Convert(node, typeof(object))).Compile()();
            }
            catch (Exception)
            {
                return false; // such as a division by zero
            }

            if (value != null) Values.Add(value);
            return true;
        }

        private static bool IsComparison(ExpressionType type) => type == ExpressionType.Equal || type == ExpressionType.NotEqual ||
            type == ExpressionType.LessThan || type == ExpressionType.LessThanOrEqual ||
            type == ExpressionType.GreaterThan || type == ExpressionType.GreaterThanOrEqual;

        private static bool IsBool(Expression node) => Unwrap(node.Type) == typeof(bool);

        private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

        /// <summary>The column, or the column converted to a type that can hold each of its values exactly.</summary>
        private bool IsColumn(Expression node)
        {
            while (node is UnaryExpression { NodeType: ExpressionType.Convert } convert)
            {
                if (!IsExact(Unwrap(convert.Operand.Type), Unwrap(convert.Type))) return false;
                node = convert.Operand;
            }

            return node == _column;
        }

        private static bool IsExact(Type from, Type to)
        {
            if (from == to) return true;
            if (from.IsEnum) return IsExact(Enum.GetUnderlyingType(from), to);
            if (!(ColumnValues.GetRange(from) is { } range))
            {
                return from == typeof(float) && to == typeof(double);
            }

            if (ColumnValues.GetRange(to) is { } target) return target.Min <= range.Min && target.Max >= range.Max;
            if (to == typeof(decimal)) return true;
            // The largest whole numbers up to which there are no gaps between floating point numbers.
            return to == typeof(double) && range.Max <= 1L << 53 || to == typeof(float) && range.Max <= 1 << 24;
        }

        /// <summary>Whether the value is the same each time, for the same value of the column if that is allowed.</summary>
        private bool IsFixed(Expression? node, bool allowColumn)
        {
            switch (node)
            {
                case ConstantExpression _:
                    return true;
                case ParameterExpression parameter:
                    return allowColumn && parameter == _column;
                case UnaryExpression unary:
                    return IsFixed(unary.Operand, allowColumn);
                case BinaryExpression binary:
                    return IsFixed(binary.Left, allowColumn) && IsFixed(binary.Right, allowColumn);
                case ConditionalExpression conditional:
                    return IsFixed(conditional.Test, allowColumn) && IsFixed(conditional.IfTrue, allowColumn) && IsFixed(conditional.IfFalse, allowColumn);
                case MemberExpression { Expression: null, Member: FieldInfo field }: // unlike DateTime.Now, which is a property
                    return field.IsLiteral || field.IsInitOnly;
                case NewExpression creation:
                    return ValueTypes.Contains(creation.Type) && creation.Arguments.All(a => IsFixed(a, allowColumn));
                case MethodCallExpression { Object: null } call: // such as DateTime.Parse and TimeSpan.FromHours
                    return ValueTypes.Contains(call.Method.DeclaringType!) && call.Arguments.All(a => IsFixed(a, allowColumn));
                default:
                    return false;
            }
        }
    }

    /// <summary>Chooses values to try for a column, so that every condition on it gives each outcome it can give.</summary>
    internal static class ColumnValues
    {
        /// <summary>The range of a type of whole numbers, or null for any other type.</summary>
        public static (decimal Min, decimal Max)? GetRange(Type type)
        {
            if (type.IsEnum) return null;
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.SByte: return (sbyte.MinValue, sbyte.MaxValue);
                case TypeCode.Byte: return (byte.MinValue, byte.MaxValue);
                case TypeCode.Int16: return (short.MinValue, short.MaxValue);
                case TypeCode.UInt16: return (ushort.MinValue, ushort.MaxValue);
                case TypeCode.Int32: return (int.MinValue, int.MaxValue);
                case TypeCode.UInt32: return (uint.MinValue, uint.MaxValue);
                case TypeCode.Int64: return (long.MinValue, long.MaxValue);
                case TypeCode.UInt64: return (ulong.MinValue, ulong.MaxValue);
                default: return null;
            }
        }

        /// <summary>
        /// Whether it is a value of an enum that has no name, such as (OrderStatus)99. One of a flags enum is a combination,
        /// and as good as any other.
        /// </summary>
        public static bool IsUnnamed(object? value) =>
            value is Enum && !Enum.IsDefined(value.GetType(), value) && !value.GetType().IsDefined(typeof(FlagsAttribute), false);

        /// <summary>
        /// The given values, one between each two neighbours, and one on either side, in order. A condition that compares a
        /// column with these values only has the same outcome for all others in between. Returns null for unknown types.
        /// </summary>
        public static List<object>? Around(Type type, IReadOnlyCollection<object> values)
        {
            if (type == typeof(bool)) return new List<object> { true, false };
            if (type == typeof(string)) return AroundText(values);
            if (type.IsEnum)
            {
                // Those with a name come first, as they make better examples.
                return Around(Enum.GetUnderlyingType(type), values.Concat(Enum.GetValues(type).Cast<object>()).ToList())?
                    .Select(v => Enum.ToObject(type, v)).OrderBy(IsUnnamed).ToList();
            }

            if (GetRange(type) is { } range)
            {
                return AroundNumbers(values.SelectMany(ToWholeNumbers), range.Min, range.Max, true)
                    .Select(v => Convert.ChangeType(v, type, null)).ToList();
            }

            if (type == typeof(decimal)) return AroundNumbers(values.Select(v => (decimal)v), decimal.MinValue, decimal.MaxValue, false).Cast<object>().ToList();
            if (type == typeof(double)) return AroundDoubles(values, v => v, double.MaxValue);
            if (type == typeof(float)) return AroundDoubles(values, v => (float)v, float.MaxValue)?.Select(v => (object)(float)(double)v).ToList();
            if (type == typeof(DateTime)) return AroundTicks(values.Select(v => ((DateTime)v).Ticks), t => new DateTime(t));
            if (type == typeof(DateTimeOffset)) return AroundTicks(values.Select(v => ((DateTimeOffset)v).UtcTicks), t => new DateTimeOffset(t, TimeSpan.Zero));
            if (type == typeof(TimeSpan)) return AroundNumbers(values.Select(v => (decimal)((TimeSpan)v).Ticks), long.MinValue, long.MaxValue, true).Select(v => (object)new TimeSpan((long)v)).ToList();
            return null;
        }

        /// <summary>1.5 becomes 1 and 2, as a comparison of whole numbers with it changes between those.</summary>
        private static IEnumerable<decimal> ToWholeNumbers(object value)
        {
            if (value is double || value is float)
            {
                var number = Convert.ToDouble(value, null);
                // Beyond this, or if it is not a number, the outcome is the same for the whole numbers that it is compared with.
                return Math.Abs(number) <= 1L << 53 ? new[] { (decimal)Math.Floor(number), (decimal)Math.Ceiling(number) } : Array.Empty<decimal>();
            }

            var exact = Convert.ToDecimal(value, null);
            return new[] { Math.Floor(exact), Math.Ceiling(exact) };
        }

        private static List<decimal> AroundNumbers(IEnumerable<decimal> values, decimal min, decimal max, bool isWhole)
        {
            var points = values.Where(v => v >= min && v <= max).Distinct().OrderBy(v => v).ToList();
            var result = new List<decimal>();
            if (points.Count == 0)
            {
                result.Add(Math.Max(min, Math.Min(0, max)));
                return result;
            }

            if (points[0] > min) result.Add(points[0] >= min + 1 ? points[0] - 1 : min);
            for (var i = 0; i < points.Count; i++)
            {
                if (i > 0)
                {
                    var middle = points[i - 1] / 2 + points[i] / 2;
                    if (isWhole) middle = Math.Floor(middle);
                    if (middle > points[i - 1] && middle < points[i]) result.Add(middle);
                }

                result.Add(points[i]);
            }

            if (points[points.Count - 1] < max) result.Add(points[points.Count - 1] <= max - 1 ? points[points.Count - 1] + 1 : max);
            return result;
        }

        private static List<object> AroundTicks(IEnumerable<long> ticks, Func<long, object> create) =>
            AroundNumbers(ticks.Select(t => (decimal)t), DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks, true).Select(v => create((long)v)).ToList();

        private static List<object>? AroundDoubles(IReadOnlyCollection<object> values, Func<double, double> convert, double max)
        {
            var points = values.Select(v => Convert.ToDouble(v, null)).Distinct().OrderBy(v => v).ToList();
            if (points.Any(p => double.IsNaN(p) || double.IsInfinity(p))) return null;
            if (points.Count == 0) return new List<object> { 0d };
            var result = new List<object>();
            var below = Round(points[0] - Math.Max(1, Math.Abs(points[0])));
            result.Add(below < points[0] ? below : double.NegativeInfinity);
            for (var i = 0; i < points.Count; i++)
            {
                if (i > 0)
                {
                    var middle = Round(points[i - 1] / 2 + points[i] / 2);
                    if (middle > points[i - 1] && middle < points[i]) result.Add(middle);
                }

                if (Round(points[i]) == points[i]) result.Add(points[i]);
            }

            var last = points[points.Count - 1];
            var above = Round(last + Math.Max(1, Math.Abs(last)));
            result.Add(above > last ? above : double.PositiveInfinity);
            return result;

            // The nearest finite value of the column's type.
            double Round(double value) => Math.Max(-max, Math.Min(max, convert(value)));
        }

        private static List<object> AroundText(IReadOnlyCollection<object> values)
        {
            var result = values.Distinct().ToList();
            var other = "other";
            while (result.Contains(other)) other += "_";
            result.Add(other);
            return result;
        }
    }
}
