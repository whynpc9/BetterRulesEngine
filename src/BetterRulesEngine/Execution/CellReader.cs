using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.ExceptionServices;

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
                if (!TryEvaluateConstant(node, out value))
                {
                    value = Expression.Lambda<Func<object?>>(Expression.Convert(node, typeof(object))).Compile()();
                }
            }
            catch (Exception)
            {
                return false; // such as a division by zero
            }

            if (value != null) Values.Add(value);
            return true;
        }

        /// <summary>Evaluates a constant expression tree directly without compiling a DynamicMethod. Returns false if unsupported.</summary>
        internal static bool TryEvaluateConstant(Expression node, out object? value)
        {
            switch (node)
            {
                case ConstantExpression constant:
                    value = constant.Value;
                    return true;
                case UnaryExpression unary:
                    return TryEvaluateUnary(unary, out value);
                case MemberExpression member:
                    return TryEvaluateMember(member, out value);
                case NewExpression creation:
                    return TryEvaluateNew(creation, out value);
                case MethodCallExpression call:
                    return TryEvaluateCall(call, out value);
                case BinaryExpression binary:
                    return TryEvaluateBinary(binary, out value);
                case ConditionalExpression conditional:
                    return TryEvaluateConditional(conditional, out value);
                default:
                    value = null;
                    return false;
            }
        }

        private static bool TryEvaluateUnary(UnaryExpression unary, out object? value)
        {
            if (!TryEvaluateConstant(unary.Operand, out var operand))
            {
                value = null;
                return false;
            }

            if (unary.Method != null)
            {
                return TryEvaluateUnaryMethod(unary, operand, out value);
            }

            switch (unary.NodeType)
            {
                case ExpressionType.Convert:
                case ExpressionType.ConvertChecked:
                    return TryEvaluateConvert(unary, operand, unary.NodeType == ExpressionType.ConvertChecked, out value);
                case ExpressionType.Negate:
                case ExpressionType.NegateChecked:
                    return TryEvaluateNegate(unary, operand, unary.NodeType == ExpressionType.NegateChecked, out value);
                case ExpressionType.UnaryPlus:
                    return TryEvaluateUnaryPlus(unary, operand, out value);
                case ExpressionType.Not:
                case ExpressionType.OnesComplement:
                    return TryEvaluateNot(unary, operand, out value);
                default:
                    value = null;
                    return false;
            }
        }

        private static bool TryEvaluateUnaryMethod(UnaryExpression unary, object? operand, out object? value)
        {
            var method = unary.Method!;
            if (!method.IsStatic || method.GetParameters().Length != 1)
            {
                value = null;
                return false;
            }

            if (operand == null)
            {
                if (unary.IsLifted)
                {
                    if (unary.IsLiftedToNull)
                    {
                        value = null;
                        return true;
                    }

                    throw new InvalidOperationException("Nullable object must have a value.");
                }

                value = InvokeStatic(method, new object?[] { null });
                return true;
            }

            if (method.DeclaringType == typeof(decimal))
            {
                if (unary.NodeType == ExpressionType.Convert || unary.NodeType == ExpressionType.ConvertChecked)
                {
                    if (Unwrap(unary.Type) == typeof(decimal) && TryConvertToDecimal(operand, out var dec))
                    {
                        value = dec;
                        return true;
                    }
                }
                else if ((unary.NodeType == ExpressionType.Negate || unary.NodeType == ExpressionType.NegateChecked) && operand is decimal d)
                {
                    value = -d;
                    return true;
                }
                else if (unary.NodeType == ExpressionType.UnaryPlus && operand is decimal dp)
                {
                    value = +dp;
                    return true;
                }
            }

            value = InvokeStatic(method, new object?[] { operand });
            return true;
        }

        private static bool TryConvertToDecimal(object operand, out decimal result)
        {
            switch (operand)
            {
                case int v: result = v; return true;
                case long v: result = v; return true;
                case short v: result = v; return true;
                case sbyte v: result = v; return true;
                case byte v: result = v; return true;
                case ushort v: result = v; return true;
                case uint v: result = v; return true;
                case ulong v: result = v; return true;
                case char v: result = v; return true;
                case float v: result = (decimal)v; return true;
                case double v: result = (decimal)v; return true;
                case decimal v: result = v; return true;
                default: result = 0m; return false;
            }
        }

        private static bool TryEvaluateConvert(UnaryExpression unary, object? operand, bool isChecked, out object? value)
        {
            var targetType = unary.Type;
            var targetUnderlying = Unwrap(targetType);
            var targetIsNullable = targetUnderlying != targetType;

            if (operand == null)
            {
                if (!targetType.IsValueType || targetIsNullable)
                {
                    value = null;
                    return true;
                }

                if (Unwrap(unary.Operand.Type) != unary.Operand.Type)
                {
                    throw new InvalidOperationException("Nullable object must have a value.");
                }

                throw new NullReferenceException();
            }

            if (targetUnderlying.IsInstanceOfType(operand))
            {
                value = operand;
                return true;
            }

            var sourceUnderlying = Unwrap(unary.Operand.Type);
            if (!sourceUnderlying.IsValueType)
            {
                if (!targetUnderlying.IsValueType) throw new InvalidCastException();
                value = null;
                return false;
            }

            return TryConvertNumeric(operand, sourceUnderlying, targetUnderlying, isChecked, out value);
        }

        private static bool IsPrimitiveNumericOrEnum(Type type)
        {
            if (type.IsEnum) return true;
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.SByte:
                case TypeCode.Byte:
                case TypeCode.Int16:
                case TypeCode.UInt16:
                case TypeCode.Int32:
                case TypeCode.UInt32:
                case TypeCode.Int64:
                case TypeCode.UInt64:
                case TypeCode.Char:
                case TypeCode.Single:
                case TypeCode.Double:
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryConvertNumeric(object operand, Type sourceType, Type targetType, bool isChecked, out object? value)
        {
            if (!IsPrimitiveNumericOrEnum(sourceType) || !IsPrimitiveNumericOrEnum(targetType))
            {
                value = null;
                return false;
            }

            var targetCode = Type.GetTypeCode(targetType);
            object converted;
            switch (Type.GetTypeCode(sourceType))
            {
                case TypeCode.SByte:
                    converted = ConvertFromSigned(sourceType.IsEnum ? Convert.ToSByte(operand, null) : (sbyte)operand, targetCode, isChecked);
                    break;
                case TypeCode.Int16:
                    converted = ConvertFromSigned(sourceType.IsEnum ? Convert.ToInt16(operand, null) : (short)operand, targetCode, isChecked);
                    break;
                case TypeCode.Int32:
                    converted = ConvertFromSigned(sourceType.IsEnum ? Convert.ToInt32(operand, null) : (int)operand, targetCode, isChecked);
                    break;
                case TypeCode.Int64:
                    converted = ConvertFromSigned(sourceType.IsEnum ? Convert.ToInt64(operand, null) : (long)operand, targetCode, isChecked);
                    break;
                case TypeCode.Byte:
                    converted = ConvertFromUnsigned(sourceType.IsEnum ? Convert.ToByte(operand, null) : (byte)operand, targetCode, isChecked);
                    break;
                case TypeCode.UInt16:
                    converted = ConvertFromUnsigned(sourceType.IsEnum ? Convert.ToUInt16(operand, null) : (ushort)operand, targetCode, isChecked);
                    break;
                case TypeCode.Char:
                    converted = ConvertFromUnsigned((char)operand, targetCode, isChecked);
                    break;
                case TypeCode.UInt32:
                    converted = ConvertFromUnsigned(sourceType.IsEnum ? Convert.ToUInt32(operand, null) : (uint)operand, targetCode, isChecked);
                    break;
                case TypeCode.UInt64:
                    converted = ConvertFromUnsigned(sourceType.IsEnum ? Convert.ToUInt64(operand, null) : (ulong)operand, targetCode, isChecked);
                    break;
                case TypeCode.Single:
                    converted = ConvertFromDouble((float)operand, targetCode, isChecked);
                    break;
                case TypeCode.Double:
                    converted = ConvertFromDouble((double)operand, targetCode, isChecked);
                    break;
                default:
                    value = null;
                    return false;
            }

            value = targetType.IsEnum ? Enum.ToObject(targetType, converted) : converted;
            return true;
        }

        private static object ConvertFromSigned(long v, TypeCode target, bool isChecked)
        {
            switch (target)
            {
                case TypeCode.SByte: return isChecked ? checked((sbyte)v) : unchecked((sbyte)v);
                case TypeCode.Byte: return isChecked ? checked((byte)v) : unchecked((byte)v);
                case TypeCode.Int16: return isChecked ? checked((short)v) : unchecked((short)v);
                case TypeCode.UInt16: return isChecked ? checked((ushort)v) : unchecked((ushort)v);
                case TypeCode.Char: return isChecked ? checked((char)v) : unchecked((char)v);
                case TypeCode.Int32: return isChecked ? checked((int)v) : unchecked((int)v);
                case TypeCode.UInt32: return isChecked ? checked((uint)v) : unchecked((uint)v);
                case TypeCode.Int64: return v;
                case TypeCode.UInt64: return isChecked ? checked((ulong)v) : unchecked((ulong)v);
                case TypeCode.Single: return (float)v;
                case TypeCode.Double: return (double)v;
                default: throw new InvalidCastException();
            }
        }

        private static object ConvertFromUnsigned(ulong v, TypeCode target, bool isChecked)
        {
            switch (target)
            {
                case TypeCode.SByte: return isChecked ? checked((sbyte)v) : unchecked((sbyte)v);
                case TypeCode.Byte: return isChecked ? checked((byte)v) : unchecked((byte)v);
                case TypeCode.Int16: return isChecked ? checked((short)v) : unchecked((short)v);
                case TypeCode.UInt16: return isChecked ? checked((ushort)v) : unchecked((ushort)v);
                case TypeCode.Char: return isChecked ? checked((char)v) : unchecked((char)v);
                case TypeCode.Int32: return isChecked ? checked((int)v) : unchecked((int)v);
                case TypeCode.UInt32: return isChecked ? checked((uint)v) : unchecked((uint)v);
                case TypeCode.Int64: return isChecked ? checked((long)v) : unchecked((long)v);
                case TypeCode.UInt64: return v;
                case TypeCode.Single: return (float)v;
                case TypeCode.Double: return (double)v;
                default: throw new InvalidCastException();
            }
        }

        private static object ConvertFromDouble(double v, TypeCode target, bool isChecked)
        {
            switch (target)
            {
                case TypeCode.SByte: return isChecked ? checked((sbyte)v) : unchecked((sbyte)v);
                case TypeCode.Byte: return isChecked ? checked((byte)v) : unchecked((byte)v);
                case TypeCode.Int16: return isChecked ? checked((short)v) : unchecked((short)v);
                case TypeCode.UInt16: return isChecked ? checked((ushort)v) : unchecked((ushort)v);
                case TypeCode.Char: return isChecked ? checked((char)v) : unchecked((char)v);
                case TypeCode.Int32: return isChecked ? checked((int)v) : unchecked((int)v);
                case TypeCode.UInt32: return isChecked ? checked((uint)v) : unchecked((uint)v);
                case TypeCode.Int64: return isChecked ? checked((long)v) : unchecked((long)v);
                case TypeCode.UInt64: return isChecked ? checked((ulong)v) : unchecked((ulong)v);
                case TypeCode.Single: return (float)v;
                case TypeCode.Double: return v;
                default: throw new InvalidCastException();
            }
        }

        private static bool TryEvaluateNegate(UnaryExpression unary, object? operand, bool isChecked, out object? value)
        {
            if (operand == null)
            {
                if (unary.IsLiftedToNull)
                {
                    value = null;
                    return true;
                }

                if (unary.IsLifted) throw new InvalidOperationException("Nullable object must have a value.");
                value = null;
                return false;
            }

            switch (operand)
            {
                case int v: value = isChecked ? checked(-v) : unchecked(-v); return true;
                case long v: value = isChecked ? checked(-v) : unchecked(-v); return true;
                case short v: value = isChecked ? checked((short)-v) : unchecked((short)-v); return true;
                case sbyte v: value = isChecked ? checked((sbyte)-v) : unchecked((sbyte)-v); return true;
                case float v: value = -v; return true;
                case double v: value = -v; return true;
                case decimal v: value = -v; return true;
                default: value = null; return false;
            }
        }

        private static bool TryEvaluateUnaryPlus(UnaryExpression unary, object? operand, out object? value)
        {
            if (operand == null)
            {
                if (unary.IsLiftedToNull)
                {
                    value = null;
                    return true;
                }

                if (unary.IsLifted) throw new InvalidOperationException("Nullable object must have a value.");
                value = null;
                return false;
            }

            if (Unwrap(unary.Type).IsInstanceOfType(operand))
            {
                value = operand;
                return true;
            }

            value = null;
            return false;
        }

        private static bool TryEvaluateNot(UnaryExpression unary, object? operand, out object? value)
        {
            if (operand == null)
            {
                if (unary.IsLiftedToNull)
                {
                    value = null;
                    return true;
                }

                if (unary.IsLifted) throw new InvalidOperationException("Nullable object must have a value.");
                value = null;
                return false;
            }

            var target = Unwrap(unary.Type);
            if (operand is bool b && target == typeof(bool))
            {
                value = !b;
                return true;
            }

            if (target.IsEnum)
            {
                switch (Type.GetTypeCode(target))
                {
                    case TypeCode.SByte: value = Enum.ToObject(target, (sbyte)~Convert.ToSByte(operand, null)); return true;
                    case TypeCode.Byte: value = Enum.ToObject(target, (byte)~Convert.ToByte(operand, null)); return true;
                    case TypeCode.Int16: value = Enum.ToObject(target, (short)~Convert.ToInt16(operand, null)); return true;
                    case TypeCode.UInt16: value = Enum.ToObject(target, (ushort)~Convert.ToUInt16(operand, null)); return true;
                    case TypeCode.Int32: value = Enum.ToObject(target, ~Convert.ToInt32(operand, null)); return true;
                    case TypeCode.UInt32: value = Enum.ToObject(target, ~Convert.ToUInt32(operand, null)); return true;
                    case TypeCode.Int64: value = Enum.ToObject(target, ~Convert.ToInt64(operand, null)); return true;
                    case TypeCode.UInt64: value = Enum.ToObject(target, ~Convert.ToUInt64(operand, null)); return true;
                    default: value = null; return false;
                }
            }

            switch (operand)
            {
                case int v: value = ~v; return true;
                case uint v: value = ~v; return true;
                case long v: value = ~v; return true;
                case ulong v: value = ~v; return true;
                case short v: value = (short)~v; return true;
                case ushort v: value = (ushort)~v; return true;
                case sbyte v: value = (sbyte)~v; return true;
                case byte v: value = (byte)~v; return true;
                default: value = null; return false;
            }
        }

        private static bool TryEvaluateMember(MemberExpression member, out object? value)
        {
            object? instance = null;
            if (member.Expression != null)
            {
                if (!TryEvaluateConstant(member.Expression, out instance))
                {
                    value = null;
                    return false;
                }

                if (Unwrap(member.Expression.Type) != member.Expression.Type)
                {
                    if (member.Member is PropertyInfo nullableProperty)
                    {
                        if (nullableProperty.Name == nameof(Nullable<int>.HasValue))
                        {
                            value = instance != null;
                            return true;
                        }

                        if (nullableProperty.Name == nameof(Nullable<int>.Value))
                        {
                            if (instance == null) throw new InvalidOperationException("Nullable object must have a value.");
                            value = instance;
                            return true;
                        }
                    }

                    value = null;
                    return false;
                }

                if (instance == null) throw new NullReferenceException();
            }

            switch (member.Member)
            {
                case FieldInfo field:
                    value = field.GetValue(instance);
                    return true;
                case PropertyInfo property when property.GetIndexParameters().Length == 0:
                    try
                    {
                        value = property.GetValue(instance);
                        return true;
                    }
                    catch (TargetInvocationException ex) when (ex.InnerException != null)
                    {
                        ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                        throw;
                    }
                default:
                    value = null;
                    return false;
            }
        }

        private static bool TryEvaluateNew(NewExpression creation, out object? value)
        {
            if (creation.Constructor == null)
            {
                if (creation.Arguments.Count == 0)
                {
                    value = Activator.CreateInstance(creation.Type);
                    return true;
                }

                value = null;
                return false;
            }

            if (HasByRefParameters(creation.Constructor) || !TryEvaluateArguments(creation.Arguments, out var args))
            {
                value = null;
                return false;
            }

            try
            {
                value = creation.Constructor.Invoke(args);
                return true;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private static bool TryEvaluateCall(MethodCallExpression call, out object? value)
        {
            if (HasByRefParameters(call.Method))
            {
                value = null;
                return false;
            }

            object? instance = null;
            if (call.Object != null)
            {
                if (Unwrap(call.Object.Type) != call.Object.Type || !TryEvaluateConstant(call.Object, out instance))
                {
                    value = null;
                    return false;
                }
            }

            if (!TryEvaluateArguments(call.Arguments, out var args))
            {
                value = null;
                return false;
            }

            if (call.Object != null && instance == null) throw new NullReferenceException();

            try
            {
                value = call.Method.Invoke(instance, args);
                return true;
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private static bool TryEvaluateBinary(BinaryExpression binary, out object? value)
        {
            if (binary.Conversion != null ||
                binary.NodeType == ExpressionType.AndAlso ||
                binary.NodeType == ExpressionType.OrElse ||
                binary.NodeType == ExpressionType.Coalesce)
            {
                value = null;
                return false;
            }

            if (!TryEvaluateConstant(binary.Left, out var left) || !TryEvaluateConstant(binary.Right, out var right))
            {
                value = null;
                return false;
            }

            if (binary.Method != null)
            {
                if (!binary.Method.IsStatic || binary.Method.GetParameters().Length != 2)
                {
                    value = null;
                    return false;
                }

                if (left == null || right == null)
                {
                    if (binary.IsLiftedToNull)
                    {
                        value = null;
                        return true;
                    }

                    if (binary.IsLifted)
                    {
                        if (binary.NodeType == ExpressionType.Equal)
                        {
                            value = left == null && right == null;
                            return true;
                        }

                        if (binary.NodeType == ExpressionType.NotEqual)
                        {
                            value = (left == null) != (right == null);
                            return true;
                        }

                        if (IsComparison(binary.NodeType))
                        {
                            value = false;
                            return true;
                        }

                        throw new InvalidOperationException("Nullable object must have a value.");
                    }
                }

                value = InvokeStatic(binary.Method, new object?[] { left, right });
                return true;
            }

            if (binary.Type == typeof(bool?) &&
                (binary.NodeType == ExpressionType.And || binary.NodeType == ExpressionType.Or) &&
                (left == null || left is bool) && (right == null || right is bool))
            {
                var lb = (bool?)left;
                var rb = (bool?)right;
                value = binary.NodeType == ExpressionType.And ? lb & rb : lb | rb;
                return true;
            }

            if (left == null || right == null)
            {
                if (binary.IsLiftedToNull)
                {
                    value = null;
                    return true;
                }

                if (binary.IsLifted)
                {
                    if (binary.NodeType == ExpressionType.Equal)
                    {
                        value = left == null && right == null;
                        return true;
                    }

                    if (binary.NodeType == ExpressionType.NotEqual)
                    {
                        value = (left == null) != (right == null);
                        return true;
                    }

                    if (IsComparison(binary.NodeType))
                    {
                        value = false;
                        return true;
                    }

                    throw new InvalidOperationException("Nullable object must have a value.");
                }

                value = null;
                return false;
            }

            var isChecked = binary.NodeType == ExpressionType.AddChecked ||
                binary.NodeType == ExpressionType.SubtractChecked ||
                binary.NodeType == ExpressionType.MultiplyChecked;
            switch (binary.NodeType)
            {
                case ExpressionType.Add:
                case ExpressionType.AddChecked:
                    if (left is int a1 && right is int b1) { value = isChecked ? checked(a1 + b1) : unchecked(a1 + b1); return true; }
                    if (left is long a2 && right is long b2) { value = isChecked ? checked(a2 + b2) : unchecked(a2 + b2); return true; }
                    if (left is double a3 && right is double b3) { value = a3 + b3; return true; }
                    if (left is float a4 && right is float b4) { value = a4 + b4; return true; }
                    break;
                case ExpressionType.Subtract:
                case ExpressionType.SubtractChecked:
                    if (left is int s1 && right is int s2) { value = isChecked ? checked(s1 - s2) : unchecked(s1 - s2); return true; }
                    if (left is long s3 && right is long s4) { value = isChecked ? checked(s3 - s4) : unchecked(s3 - s4); return true; }
                    if (left is double s5 && right is double s6) { value = s5 - s6; return true; }
                    if (left is float s7 && right is float s8) { value = s7 - s8; return true; }
                    break;
                case ExpressionType.Multiply:
                case ExpressionType.MultiplyChecked:
                    if (left is int m1 && right is int m2) { value = isChecked ? checked(m1 * m2) : unchecked(m1 * m2); return true; }
                    if (left is long m3 && right is long m4) { value = isChecked ? checked(m3 * m4) : unchecked(m3 * m4); return true; }
                    if (left is double m5 && right is double m6) { value = m5 * m6; return true; }
                    if (left is float m7 && right is float m8) { value = m7 * m8; return true; }
                    break;
                case ExpressionType.Divide:
                    if (left is int d1 && right is int d2) { value = d1 / d2; return true; }
                    if (left is long d3 && right is long d4) { value = d3 / d4; return true; }
                    if (left is double d5 && right is double d6) { value = d5 / d6; return true; }
                    if (left is float d7 && right is float d8) { value = d7 / d8; return true; }
                    break;
                case ExpressionType.Modulo:
                    if (left is int r1 && right is int r2) { value = r1 % r2; return true; }
                    if (left is long r3 && right is long r4) { value = r3 % r4; return true; }
                    if (left is double r5 && right is double r6) { value = r5 % r6; return true; }
                    if (left is float r7 && right is float r8) { value = r7 % r8; return true; }
                    break;
            }

            value = null;
            return false;
        }

        private static bool TryEvaluateConditional(ConditionalExpression conditional, out object? value)
        {
            if (!TryEvaluateConstant(conditional.Test, out var test) || !(test is bool condition))
            {
                value = null;
                return false;
            }

            return TryEvaluateConstant(condition ? conditional.IfTrue : conditional.IfFalse, out value);
        }

        private static bool HasByRefParameters(MethodBase method)
        {
            var parameters = method.GetParameters();
            for (var i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].ParameterType.IsByRef) return true;
            }

            return false;
        }

        private static bool TryEvaluateArguments(IList<Expression> arguments, out object?[] values)
        {
            if (arguments.Count == 0)
            {
                values = Array.Empty<object?>();
                return true;
            }

            values = new object?[arguments.Count];
            for (var i = 0; i < arguments.Count; i++)
            {
                if (!TryEvaluateConstant(arguments[i], out values[i])) return false;
            }

            return true;
        }

        private static object? InvokeStatic(MethodInfo method, object?[] args)
        {
            try
            {
                return method.Invoke(null, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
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

        /// <summary>Whether <see cref="Around"/> supports values of <paramref name="type"/>.</summary>
        public static bool IsSupported(Type type) =>
            type == typeof(bool) || type == typeof(string) || type.IsEnum || GetRange(type) != null ||
            type == typeof(decimal) || type == typeof(double) || type == typeof(float) ||
            type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan);

        /// <summary>
        /// The given values, one between each two neighbours, and one on either side, in order. A condition that compares a
        /// column with these values only has the same outcome for all others in between. Returns null for unknown types.
        /// </summary>
        public static List<object>? Around(Type type, IReadOnlyCollection<object> values)
        {
            if (type == typeof(bool)) return new List<object>(2) { true, false };
            if (type == typeof(string)) return AroundText(values);
            if (type.IsEnum)
            {
                var enumValues = Enum.GetValues(type);
                var combined = new List<object>(values.Count + enumValues.Length);
                foreach (var v in values) combined.Add(v);
                foreach (var v in enumValues) combined.Add(v!);
                var underlying = Around(Enum.GetUnderlyingType(type), combined);
                if (underlying == null) return null;
                var enumResult = new List<object>(underlying.Count);
                for (var i = 0; i < underlying.Count; i++) enumResult.Add(Enum.ToObject(type, underlying[i]));
                return enumResult;
            }

            if (GetRange(type) is { } range)
            {
                var raw = new List<decimal>(values.Count);
                foreach (var v in values) AddWholeNumbers(v, raw, range.Min, range.Max);
                var nums = AroundSortedNumbers(raw, range.Min, range.Max, true);
                var code = Type.GetTypeCode(type);
                var result = new List<object>(nums.Count);
                for (var i = 0; i < nums.Count; i++) result.Add(BoxWholeNumber(nums[i], code));
                return result;
            }

            if (type == typeof(decimal))
            {
                var raw = new List<decimal>(values.Count);
                foreach (var v in values) raw.Add((decimal)v);
                var nums = AroundSortedNumbers(raw, decimal.MinValue, decimal.MaxValue, false);
                var result = new List<object>(nums.Count);
                for (var i = 0; i < nums.Count; i++) result.Add(nums[i]);
                return result;
            }

            if (type == typeof(double)) return AroundDoubles(values, v => v, double.MaxValue);
            if (type == typeof(float))
            {
                var doubles = AroundDoubles(values, v => (float)v, float.MaxValue);
                if (doubles == null) return null;
                var result = new List<object>(doubles.Count);
                for (var i = 0; i < doubles.Count; i++) result.Add((float)(double)doubles[i]);
                return result;
            }

            if (type == typeof(DateTime))
            {
                var raw = new List<decimal>(values.Count);
                foreach (var v in values) raw.Add(((DateTime)v).Ticks);
                var nums = AroundSortedNumbers(raw, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks, true);
                var result = new List<object>(nums.Count);
                for (var i = 0; i < nums.Count; i++) result.Add(new DateTime((long)nums[i]));
                return result;
            }

            if (type == typeof(DateTimeOffset))
            {
                var raw = new List<decimal>(values.Count);
                foreach (var v in values) raw.Add(((DateTimeOffset)v).UtcTicks);
                var nums = AroundSortedNumbers(raw, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks, true);
                var result = new List<object>(nums.Count);
                for (var i = 0; i < nums.Count; i++) result.Add(new DateTimeOffset((long)nums[i], TimeSpan.Zero));
                return result;
            }

            if (type == typeof(TimeSpan))
            {
                var raw = new List<decimal>(values.Count);
                foreach (var v in values) raw.Add(((TimeSpan)v).Ticks);
                var nums = AroundSortedNumbers(raw, long.MinValue, long.MaxValue, true);
                var result = new List<object>(nums.Count);
                for (var i = 0; i < nums.Count; i++) result.Add(new TimeSpan((long)nums[i]));
                return result;
            }

            return null;
        }

        private static object BoxWholeNumber(decimal value, TypeCode code)
        {
            switch (code)
            {
                case TypeCode.SByte: return (sbyte)value;
                case TypeCode.Byte: return (byte)value;
                case TypeCode.Int16: return (short)value;
                case TypeCode.UInt16: return (ushort)value;
                case TypeCode.Int32: return (int)value;
                case TypeCode.UInt32: return (uint)value;
                case TypeCode.Int64: return (long)value;
                case TypeCode.UInt64: return (ulong)value;
                default: throw new InvalidCastException();
            }
        }

        /// <summary>1.5 becomes 1 and 2, as a comparison of whole numbers with it changes between those.</summary>
        private static void AddWholeNumbers(object value, List<decimal> target, decimal min, decimal max)
        {
            decimal floor;
            decimal ceiling;
            if (value is double || value is float)
            {
                var number = Convert.ToDouble(value, null);
                // Beyond this, or if it is not a number, the outcome is the same for the whole numbers that it is compared with.
                if (!(Math.Abs(number) <= 1L << 53)) return;
                floor = (decimal)Math.Floor(number);
                ceiling = (decimal)Math.Ceiling(number);
            }
            else
            {
                var exact = Convert.ToDecimal(value, null);
                floor = Math.Floor(exact);
                ceiling = Math.Ceiling(exact);
            }

            if (floor >= min && floor <= max) target.Add(floor);
            if (ceiling != floor && ceiling >= min && ceiling <= max) target.Add(ceiling);
        }

        private static List<decimal> AroundSortedNumbers(List<decimal> raw, decimal min, decimal max, bool isWhole)
        {
            var pointsCount = 0;
            for (var i = 0; i < raw.Count; i++)
            {
                var v = raw[i];
                if (v >= min && v <= max) raw[pointsCount++] = v;
            }

            if (pointsCount == 0)
            {
                return new List<decimal>(1) { Math.Max(min, Math.Min(0, max)) };
            }

            raw.Sort(0, pointsCount, Comparer<decimal>.Default);

            // Deduplicate in-place.
            var uniqueCount = 1;
            for (var i = 1; i < pointsCount; i++)
            {
                if (raw[i] != raw[uniqueCount - 1]) raw[uniqueCount++] = raw[i];
            }

            var result = new List<decimal>(uniqueCount * 2 + 2);
            if (raw[0] > min) result.Add(raw[0] >= min + 1 ? raw[0] - 1 : min);
            for (var i = 0; i < uniqueCount; i++)
            {
                if (i > 0)
                {
                    var middle = raw[i - 1] / 2 + raw[i] / 2;
                    if (isWhole) middle = Math.Floor(middle);
                    if (middle > raw[i - 1] && middle < raw[i]) result.Add(middle);
                }

                result.Add(raw[i]);
            }

            if (raw[uniqueCount - 1] < max) result.Add(raw[uniqueCount - 1] <= max - 1 ? raw[uniqueCount - 1] + 1 : max);
            return result;
        }

        private static List<object>? AroundDoubles(IReadOnlyCollection<object> values, Func<double, double> convert, double max)
        {
            var raw = new List<double>(values.Count);
            foreach (var v in values)
            {
                var d = Convert.ToDouble(v, null);
                if (double.IsNaN(d) || double.IsInfinity(d)) return null;
                raw.Add(d);
            }

            if (raw.Count == 0) return new List<object>(1) { 0d };
            raw.Sort();
            var uniqueCount = 1;
            for (var i = 1; i < raw.Count; i++)
            {
                if (raw[i] != raw[uniqueCount - 1]) raw[uniqueCount++] = raw[i];
            }

            var result = new List<object>(uniqueCount * 2 + 2);
            var below = Round(raw[0] - Math.Max(1, Math.Abs(raw[0])));
            result.Add(below < raw[0] ? below : double.NegativeInfinity);
            for (var i = 0; i < uniqueCount; i++)
            {
                if (i > 0)
                {
                    var middle = Round(raw[i - 1] / 2 + raw[i] / 2);
                    if (middle > raw[i - 1] && middle < raw[i]) result.Add(middle);
                }

                if (Round(raw[i]) == raw[i]) result.Add(raw[i]);
            }

            var last = raw[uniqueCount - 1];
            var above = Round(last + Math.Max(1, Math.Abs(last)));
            result.Add(above > last ? above : double.PositiveInfinity);
            return result;

            // The nearest finite value of the column's type.
            double Round(double value) => Math.Max(-max, Math.Min(max, convert(value)));
        }

        private static List<object> AroundText(IReadOnlyCollection<object> values)
        {
            var seen = new HashSet<object>();
            var result = new List<object>(values.Count + 1);
            foreach (var v in values)
            {
                if (seen.Add(v)) result.Add(v);
            }

            var other = "other";
            while (seen.Contains(other)) other += "_";
            result.Add(other);
            return result;
        }
    }
}
