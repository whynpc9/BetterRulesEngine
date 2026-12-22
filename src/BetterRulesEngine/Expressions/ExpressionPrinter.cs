using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace BetterRulesEngine
{
    /// <summary>
    /// Writes part of an expression tree the way a rule author would, for error messages. Trees do not know their source
    /// text, so spacing and the like can differ from it. Conversions are left out, as the parser adds most of them.
    /// </summary>
    internal static class ExpressionPrinter
    {
        private const int MaxLength = 200;

        private static readonly Dictionary<ExpressionType, string> Operators = new Dictionary<ExpressionType, string>
        {
            [ExpressionType.Add] = "+", [ExpressionType.AddChecked] = "+", [ExpressionType.Subtract] = "-",
            [ExpressionType.SubtractChecked] = "-", [ExpressionType.Multiply] = "*", [ExpressionType.MultiplyChecked] = "*",
            [ExpressionType.Divide] = "/", [ExpressionType.Modulo] = "%", [ExpressionType.Equal] = "==",
            [ExpressionType.NotEqual] = "!=", [ExpressionType.LessThan] = "<", [ExpressionType.LessThanOrEqual] = "<=",
            [ExpressionType.GreaterThan] = ">", [ExpressionType.GreaterThanOrEqual] = ">=", [ExpressionType.AndAlso] = "&&",
            [ExpressionType.OrElse] = "||", [ExpressionType.And] = "&", [ExpressionType.Or] = "|", [ExpressionType.ExclusiveOr] = "^",
            [ExpressionType.LeftShift] = "<<", [ExpressionType.RightShift] = ">>", [ExpressionType.Coalesce] = "??",
        };

        public static string Print(Expression node) => Shorten(Write(node));

        /// <summary>What a node does to its first operand, such as <c>.StartsWith("A")</c>.</summary>
        public static string PrintAccess(Expression node) => Shorten(WriteAccess(node) ?? Write(node));

        /// <summary>Whether the call is written as <c>source.Method(...)</c> although the method is static.</summary>
        public static bool IsExtensionCall(MethodCallExpression call) =>
            call.Object == null && call.Arguments.Count > 0 && call.Method.IsDefined(typeof(ExtensionAttribute), false);

        private static string Shorten(string text) => text.Length <= MaxLength ? text : text.Substring(0, MaxLength) + "...";

        private static string Write(Expression node)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            switch (node)
            {
                case ParameterExpression parameter:
                    return string.IsNullOrEmpty(parameter.Name) ? "it" : parameter.Name!;
                case ConstantExpression constant:
                    return WriteConstant(constant);
                case MemberExpression { Expression: null } member:
                    return $"{TypeName(member.Member.DeclaringType)}.{member.Member.Name}";
                case MethodCallExpression call when IsConcat(call):
                    return $"{WriteOperand(call.Arguments[0])} + {WriteOperand(call.Arguments[1])}";
                case MethodCallExpression call when call.Object == null && !IsExtensionCall(call):
                    return $"{TypeName(call.Method.DeclaringType)}.{call.Method.Name}({WriteAll(call.Arguments)})";
                case MemberExpression _:
                case MethodCallExpression _:
                case IndexExpression { Object: { } }:
                case BinaryExpression { NodeType: ExpressionType.ArrayIndex }:
                    return WriteOperand(GetTarget(node)) + WriteAccess(node);
                case BinaryExpression binary when Operators.TryGetValue(binary.NodeType, out var symbol):
                    return $"{WriteOperand(binary.Left)} {symbol} {WriteOperand(binary.Right)}";
                case UnaryExpression { NodeType: ExpressionType.Not } not:
                    return "!" + WriteOperand(not.Operand);
                case UnaryExpression { NodeType: ExpressionType.Negate } negate:
                    return "-" + WriteOperand(negate.Operand);
                case UnaryExpression { NodeType: ExpressionType.ArrayLength } length:
                    return WriteOperand(length.Operand) + ".Length";
                case UnaryExpression unary when IsTransparent(unary):
                    return Write(unary.Operand);
                case ConditionalExpression conditional:
                    return $"{WriteOperand(conditional.Test)} ? {WriteOperand(conditional.IfTrue)} : {WriteOperand(conditional.IfFalse)}";
                case LambdaExpression lambda:
                    var names = string.Join(", ", lambda.Parameters.Select(Write));
                    return $"{(lambda.Parameters.Count == 1 ? names : $"({names})")} => {Write(lambda.Body)}";
                case InvocationExpression invocation:
                    return $"{WriteOperand(invocation.Expression)}({WriteAll(invocation.Arguments)})";
                case MemberInitExpression init:
                    return $"new {TypeName(init.Type)}(...)";
                case NewExpression create:
                    return $"new {TypeName(create.Type)}({WriteAll(create.Arguments)})";
                case NewArrayExpression array:
                    return $"new[] {{ {WriteAll(array.Expressions)} }}";
                case DynamicExpression { Binder: System.Dynamic.GetMemberBinder binder } dynamic:
                    return WriteOperand(dynamic.Arguments[0]) + "." + binder.Name;
                default:
                    return node.ToString();
            }
        }

        private static Expression GetTarget(Expression node) => node switch
        {
            MemberExpression member => member.Expression!,
            MethodCallExpression call => call.Object ?? call.Arguments[0],
            IndexExpression index => index.Object!,
            _ => ((BinaryExpression)node).Left,
        };

        private static string? WriteAccess(Expression node)
        {
            switch (node)
            {
                case MemberExpression member:
                    return "." + member.Member.Name;
                case MethodCallExpression { Object: { }, Method: { IsSpecialName: true } } call when call.Method.Name == "get_Item" || call.Method.Name == "get_Chars":
                    return $"[{WriteAll(call.Arguments)}]";
                case MethodCallExpression call:
                    return $".{call.Method.Name}({WriteAll(call.Object == null ? call.Arguments.Skip(1) : call.Arguments)})";
                case IndexExpression index:
                    return $"[{WriteAll(index.Arguments)}]";
                case BinaryExpression { NodeType: ExpressionType.ArrayIndex } index:
                    return $"[{Write(index.Right)}]";
                case UnaryExpression { NodeType: ExpressionType.ArrayLength }:
                    return ".Length";
                case DynamicExpression { Binder: System.Dynamic.GetMemberBinder binder }:
                    return "." + binder.Name;
                default:
                    return null;
            }
        }

        private static string WriteOperand(Expression node)
        {
            while (node is UnaryExpression unary && IsTransparent(unary)) node = unary.Operand;
            var text = Write(node);
            var isCompound = node is BinaryExpression { NodeType: not ExpressionType.ArrayIndex } || node is ConditionalExpression ||
                node is LambdaExpression || node is MethodCallExpression call && IsConcat(call);
            return isCompound ? $"({text})" : text;
        }

        private static string WriteAll(IEnumerable<Expression> nodes) => string.Join(", ", nodes.Select(Write));

        // Values other than literals may be data, which does not belong in a message.
        private static string WriteConstant(ConstantExpression constant)
        {
            switch (constant.Value)
            {
                case null: return "null";
                case string text: return "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                case char c: return $"'{c}'";
                case bool b: return b ? "true" : "false";
                case Enum e: return $"{TypeName(e.GetType())}.{e}";
                case decimal m: return m.ToString(CultureInfo.InvariantCulture) + "m";
                case IFormattable number when constant.Value.GetType().IsPrimitive: return number.ToString(null, CultureInfo.InvariantCulture);
                case Type type: return TypeName(type);
                default: return $"({TypeName(constant.Value.GetType())})";
            }
        }

        private static bool IsConcat(MethodCallExpression call) =>
            call.Method.DeclaringType == typeof(string) && call.Method.Name == nameof(string.Concat) && call.Arguments.Count == 2;

        private static bool IsTransparent(UnaryExpression node) => node.NodeType == ExpressionType.Convert ||
            node.NodeType == ExpressionType.ConvertChecked || node.NodeType == ExpressionType.Quote || node.NodeType == ExpressionType.TypeAs;

        public static string TypeName(Type? type)
        {
            if (type == null) return "";
            if (Nullable.GetUnderlyingType(type) is { } underlying) return underlying.Name + "?";
            var name = type.Name;
            var generic = name.IndexOf('`');
            return generic < 0 ? name : name.Substring(0, generic);
        }
    }
}
